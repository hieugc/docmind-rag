using System.ClientModel;

namespace DocMind.Application.Services;

internal static class RetryPolicy
{
    internal static Task DelayAsync(CancellationToken ct) => Task.Delay(Random.Shared.Next(100, 301), ct);

    internal static bool IsTransient(Exception ex) => ex switch
    {
        HttpRequestException http => http.StatusCode is null || (int)http.StatusCode.Value is 408 or 429 or >= 500,
        ClientResultException client => client.Status is 0 or 408 or 429 or >= 500,
        _ => false
    };
}
