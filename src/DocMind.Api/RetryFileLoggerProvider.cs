using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace DocMind.Api;

// Persists only explicitly tagged, sanitized retry events; never format arbitrary log messages.
public sealed class RetryFileLoggerProvider : ILoggerProvider
{
    public const int RetryEventId = 42701;
    private const long MaxFileBytes = 10 * 1024 * 1024;
    private const int MaxLineBytes = 4096;
    private readonly string path;
    private readonly Channel<byte[]> queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait
    });
    private readonly Task writer;
    private int warned;
    private int disposed;

    public RetryFileLoggerProvider(string path)
    {
        this.path = path;
        writer = Task.Run(WriteLoopAsync);
    }

    public ILogger CreateLogger(string categoryName) => new RetryLogger(this, categoryName);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        queue.Writer.TryComplete();
        try { if (!writer.Wait(TimeSpan.FromSeconds(2))) WarnOnce(); }
        catch (AggregateException) { WarnOnce(); }
    }

    private void Write<TState>(string category, TState state)
    {
        try
        {
            var fields = new Dictionary<string, object?>();
            if (state is IEnumerable<KeyValuePair<string, object?>> values)
                foreach (var value in values)
                    if (value.Key is "OperationId" or "Attempt" or "FailureType" or "Outcome")
                        fields[value.Key] = value.Value;
            var line = JsonSerializer.Serialize(new { timestampUtc = DateTimeOffset.UtcNow, category, traceId = Activity.Current?.TraceId.ToString(), fields });
            var bytes = Encoding.UTF8.GetBytes(line + Environment.NewLine);
            if (bytes.Length > MaxLineBytes || !queue.Writer.TryWrite(bytes)) WarnOnce();
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            WarnOnce();
        }
    }

    private async Task WriteLoopAsync()
    {
        await foreach (var bytes in queue.Reader.ReadAllAsync())
        {
            try
            {
                var fullPath = Path.GetFullPath(path);
                var directory = Path.GetDirectoryName(fullPath) ?? throw new ArgumentException("Invalid log path.");
                Directory.CreateDirectory(directory);
                await using var stream = new FileStream(fullPath, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, useAsync: true);
                if (stream.Length + bytes.Length > MaxFileBytes) { WarnOnce(); continue; }
                await stream.WriteAsync(bytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                WarnOnce();
            }
        }
    }

    private void WarnOnce()
    {
        if (Interlocked.Exchange(ref warned, 1) != 0) return;
        try { Console.Error.WriteLine("Retry log unavailable, full, or saturated; some events were dropped."); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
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
