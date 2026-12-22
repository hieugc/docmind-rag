namespace DocMind.Application.Services;

internal static class RetryPolicy
{
    internal static bool IsTransient(HttpRequestException ex) =>
        ex.StatusCode is null || (int)ex.StatusCode.Value is 408 or 429 or >= 500;
}
