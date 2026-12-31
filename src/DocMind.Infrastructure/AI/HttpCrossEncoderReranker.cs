using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using Microsoft.Extensions.Logging;

namespace DocMind.Infrastructure.AI;

public sealed partial class HttpCrossEncoderReranker(IHttpClientFactory clients, Uri endpoint, string api,
    string? model, string? key, int timeoutMs, double? minScore = null, int maxConcurrency = 4,
    ILogger<HttpCrossEncoderReranker>? logger = null) : IReranker
{
    // Process-wide bulkhead matching TEI --max-batch-requests (default 4) across all concurrent users/eval/overview.
    private readonly SemaphoreSlim _bulkhead = new(Math.Clamp(maxConcurrency, 1, 64), Math.Clamp(maxConcurrency, 1, 64));

    public bool IsEnabled => true;

    public async Task<RerankOutcome> RerankAsync(string query, IReadOnlyList<RetrievalResult> candidates,
        int topK, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var count = Math.Min(topK, candidates.Count);
        if (count <= 0 || candidates.Count == 0) return new(candidates.Take(count).ToArray(), 0, false, false);
        using var activity = DocMindTelemetry.ActivitySource.StartActivity("retrieval.rerank");
        var clock = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeoutMs);
        try
        {
            using var client = clients.CreateClient("CrossEncoder");
            client.MaxResponseContentBufferSize = 1024 * 1024;
            var passages = candidates.Select(FormatPassage).ToArray();
            var tei = api == "tei";
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = tei ? JsonContent.Create(new { query, texts = passages, truncate = true })
                    : JsonContent.Create(new { query, documents = passages, model, top_n = count })
            };
            if (!string.IsNullOrWhiteSpace(key))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            await _bulkhead.WaitAsync(deadline.Token);
            using var response = await SendUnderBulkheadAsync(client, request, deadline.Token);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(deadline.Token));
            var rows = tei ? json.RootElement : json.RootElement.GetProperty("results");
            if (rows.GetArrayLength() > candidates.Count)
                throw new InvalidDataException();
            var scores = new Dictionary<int, double>();
            foreach (var row in rows.EnumerateArray())
            {
                var index = row.GetProperty("index").GetInt32();
                var score = row.GetProperty(tei ? "score" : "relevance_score").GetDouble();
                if ((uint)index >= candidates.Count || !double.IsFinite(score) || !scores.TryAdd(index, score))
                    throw new InvalidDataException();
            }
            deadline.Token.ThrowIfCancellationRequested();
            var topScore = scores.Count > 0 ? (double?)Math.Round(scores.Values.Max(), 6) : null;
            var rankedPairs = scores.OrderByDescending(p => p.Value).ThenBy(p => p.Key)
                .Take(count)
                .Select(p => (Item: candidates[p.Key], Score: Math.Round(p.Value, 6)))
                .ToArray();
            var scoreMap = new Dictionary<Guid, double>(rankedPairs.Length);
            foreach (var pair in rankedPairs)
                scoreMap.TryAdd(pair.Item.ChunkId, pair.Score);

            if (minScore is double threshold && double.IsFinite(threshold))
            {
                var kept = rankedPairs.Where(pair => pair.Score >= threshold).Select(pair => pair.Item).ToArray();
                return new(kept, clock.ElapsedMilliseconds, true, false,
                    CutoffApplied: true, FilteredCount: rankedPairs.Length - kept.Length, TopScore: topScore, Scores: scoreMap);
            }

            return new(rankedPairs.Select(pair => pair.Item).ToArray(), clock.ElapsedMilliseconds, true, false,
                CutoffApplied: false, FilteredCount: 0, TopScore: topScore, Scores: scoreMap);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException
            or OperationCanceledException or KeyNotFoundException or FormatException or InvalidDataException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            var reason = ClassifyFallbackReason(ex);
            activity?.SetTag("rerank.fallback", reason);
            DocMindTelemetry.RerankerFallback.Add(
                1,
                new KeyValuePair<string, object?>("reason", reason),
                new KeyValuePair<string, object?>("api", api));
            logger?.LogWarning(
                "Cross-encoder reranker fallback triggered (reason={Reason}, api={Api}, elapsedMs={ElapsedMs}, candidates={CandidateCount})",
                reason, api, clock.ElapsedMilliseconds, candidates.Count);
            return new(candidates.Take(count).ToArray(), clock.ElapsedMilliseconds, false, true);
        }
    }

    private static string ClassifyFallbackReason(Exception ex) => ex switch
    {
        OperationCanceledException or TimeoutException => "timeout",
        HttpRequestException => "http_error",
        JsonException or InvalidDataException or FormatException or KeyNotFoundException => "invalid_response",
        IOException => "io_error",
        _ => "invalid_operation"
    };

    private async Task<HttpResponseMessage> SendUnderBulkheadAsync(
        HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await client.SendAsync(request, ct);
        }
        finally
        {
            _bulkhead.Release();
        }
    }

    private static string FormatPassage(RetrievalResult candidate)
    {
        var parts = new List<string>(3);
        var cleanXpath = SimplifyXpath(candidate.SourceMeta?.Xpath);
        if (!string.IsNullOrWhiteSpace(cleanXpath))
            parts.Add(cleanXpath);
        if (!string.IsNullOrWhiteSpace(candidate.SourceMeta?.Sheet))
            parts.Add($"Sheet: {candidate.SourceMeta.Sheet}");
        var section = candidate.SectionTitle?.Trim();
        if (!string.IsNullOrWhiteSpace(section)
            && (cleanXpath is null || !cleanXpath.EndsWith(section, StringComparison.OrdinalIgnoreCase))
            && !string.Equals(section, candidate.FileName, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(section, Path.GetFileNameWithoutExtension(candidate.FileName), StringComparison.OrdinalIgnoreCase))
        {
            parts.Add(section);
        }

        return parts.Count == 0 ? candidate.Content : $"[{string.Join(" | ", parts)}]\n{candidate.Content}";
    }

    private static string? SimplifyXpath(string? xpath)
    {
        if (string.IsNullOrWhiteSpace(xpath)) return null;
        var steps = xpath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (steps.Length == 0) return null;
        var cleaned = new List<string>(steps.Length);
        foreach (var step in steps)
        {
            var match = LocalNameStep().Match(step);
            if (match.Success)
                cleaned.Add($"{match.Groups[1].Value}{match.Groups[2].Value}");
            else
                cleaned.Add(step);
        }
        return cleaned.Count == 0 ? null : string.Join(" / ", cleaned);
    }

    [GeneratedRegex(@"^\*\[local-name\(\)='([^']+)'[^\]]*\](\[\d+\])?$", RegexOptions.CultureInvariant)]
    private static partial Regex LocalNameStep();
}
