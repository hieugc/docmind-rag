using System.ClientModel;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace DocMind.Application.Services;

internal static partial class RetryPolicy
{
    private const int MinRateLimitDelaySeconds = 1;
    private const int MaxRateLimitDelaySeconds = 60;
    private const int MaxBodyRetryDelaySeconds = 65;

    [GeneratedRegex(@"""retryDelay""\s*:\s*""([0-9]+(?:\.[0-9]+)?)s""|retry\s+in\s+([0-9]+(?:\.[0-9]+)?)s", RegexOptions.IgnoreCase)]
    private static partial Regex BodyRetryDelayRegex();

    [GeneratedRegex(@"requests?\s+per\s+day|RequestsPerDay|retry\s+in\s+(?:[0-9]+d|[0-9]+h)", RegexOptions.IgnoreCase)]
    private static partial Regex DailyQuotaRegex();

    internal static Task DelayAsync(CancellationToken ct) => Task.Delay(Random.Shared.Next(100, 301), ct);

    internal static bool IsTransient(Exception ex)
    {
        if (IsDailyQuotaExhausted(ex)) return false;
        return ex switch
        {
            HttpRequestException http => http.StatusCode is null || (int)http.StatusCode.Value is 408 or 429 or >= 500,
            ClientResultException client => client.Status is 0 or 408 or 429 or >= 500,
            _ => false
        };
    }

    internal static bool IsDailyQuotaExhausted(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            var body = current is ClientResultException client ? TryReadRawContent(client) : null;
            if ((!string.IsNullOrWhiteSpace(body) && DailyQuotaRegex().IsMatch(body))
                || (!string.IsNullOrWhiteSpace(current.Message) && DailyQuotaRegex().IsMatch(current.Message)))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool IsRateLimitedOrOverloaded(Exception ex)
    {
        if (IsDailyQuotaExhausted(ex)) return false;
        for (var current = ex; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable }:
                case ClientResultException { Status: 429 or 503 }:
                    return true;
            }
        }

        return false;
    }

    internal static TimeSpan? TryGetRetryAfter(Exception ex, TimeProvider? timeProvider = null)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is ClientResultException client)
            {
                if (client.GetRawResponse()?.Headers.TryGetValue("Retry-After", out var raw) == true &&
                    !string.IsNullOrWhiteSpace(raw))
                {
                    var trimmed = raw.Trim();
                    if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
                        double.IsFinite(seconds))
                    {
                        var clamped = Math.Clamp(seconds, MinRateLimitDelaySeconds, MaxRateLimitDelaySeconds);
                        return TimeSpan.FromSeconds(clamped);
                    }

                    if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var retryAt))
                    {
                        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
                        var delta = Math.Clamp((retryAt - now).TotalSeconds, MinRateLimitDelaySeconds, MaxRateLimitDelaySeconds);
                        return TimeSpan.FromSeconds(delta);
                    }
                }

                // Gemini OpenAI-compat omits the Retry-After HTTP header and puts retryDelay / "retry in Xs" in JSON body.
                var body = TryReadRawContent(client);
                if (TryParseBodyRetryDelay(body) is { } bodyDelay)
                    return bodyDelay;
            }

            if (TryParseBodyRetryDelay(current.Message) is { } messageDelay)
                return messageDelay;
        }

        return null;
    }

    private static string? TryReadRawContent(ClientResultException client)
    {
        try
        {
            var content = client.GetRawResponse()?.Content;
            return content is not null && !content.IsEmpty ? content.ToString() : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static TimeSpan? TryParseBodyRetryDelay(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        TimeSpan? longest = null;
        foreach (Match match in BodyRetryDelayRegex().Matches(text))
        {
            var rawSeconds = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            if (double.TryParse(rawSeconds, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                && double.IsFinite(seconds) && seconds > 0)
            {
                // Add 1s buffer above reported ceiling so requests do not land milliseconds inside the active quota window.
                var buffered = TimeSpan.FromSeconds(Math.Clamp(Math.Ceiling(seconds) + 1d, 2d, MaxBodyRetryDelaySeconds));
                if (longest is null || buffered > longest.Value)
                    longest = buffered;
            }
        }
        return longest;
    }

    internal static Task DelayRateLimitAsync(
        Exception ex,
        int retryAttempt,
        TimeProvider? timeProvider,
        CancellationToken ct)
    {
        var provider = timeProvider ?? TimeProvider.System;
        var baseDelay = TryGetRetryAfter(ex, provider)
            ?? TimeSpan.FromSeconds(Math.Min(30, 3 * (1 << Math.Clamp(retryAttempt - 1, 0, 4))))
            + TimeSpan.FromMilliseconds(Random.Shared.Next(100, 501));

        return Task.Delay(baseDelay, provider, ct);
    }
}
