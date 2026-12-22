using System.Diagnostics;
using System.Text.Json;

namespace DocMind.Api;

// Persists only explicitly tagged, sanitized retry events; never format arbitrary log messages.
public sealed class RetryFileLoggerProvider(string path) : ILoggerProvider
{
    public const int RetryEventId = 42701;
    private readonly object gate = new();

    public ILogger CreateLogger(string categoryName) => new RetryLogger(this, categoryName);
    public void Dispose() { }

    private void Write<TState>(string category, TState state)
    {
        var fields = new Dictionary<string, object?>();
        if (state is IEnumerable<KeyValuePair<string, object?>> values)
            foreach (var value in values)
                if (value.Key is "OperationId" or "Attempt" or "FailureType" or "Outcome")
                    fields[value.Key] = value.Value;
        var line = JsonSerializer.Serialize(new { timestampUtc = DateTimeOffset.UtcNow, category, traceId = Activity.Current?.TraceId.ToString(), fields });
        lock (gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Retry log write failed ({ex.GetType().Name}).");
            }
        }
    }

    private sealed class RetryLogger(RetryFileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel) && eventId.Id == RetryEventId) owner.Write(category, state);
        }
    }
}
