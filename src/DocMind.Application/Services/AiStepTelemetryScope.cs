namespace DocMind.Application.Services;

/// <summary>
/// Ambient step label propagated across async AI client calls so token telemetry
/// can attribute input, output, cached, and reasoning tokens per pipeline stage.
/// </summary>
public static class AiStepTelemetryScope
{
    private static readonly AsyncLocal<string?> Step = new();

    public static string? CurrentStep => Step.Value;

    public static IDisposable Push(string step)
    {
        var previous = Step.Value;
        Step.Value = step;
        return new PopScope(previous);
    }

    private sealed class PopScope(string? previous) : IDisposable
    {
        public void Dispose() => Step.Value = previous;
    }
}
