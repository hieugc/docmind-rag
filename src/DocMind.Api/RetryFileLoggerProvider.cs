using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using DocMind.Application.Services;

namespace DocMind.Api;

// Persists only explicitly tagged, sanitized retry events for local diagnostics; never use as an audit log.
public sealed class RetryFileLoggerProvider : ILoggerProvider
{
    public const int RetryEventId = 42701;
    private const long MaxFileBytes = 10 * 1024 * 1024;
    private const int MaxLineBytes = 4096;
    private readonly string path;
    private readonly Action<string> warningSink;
    private readonly Channel<byte[]> queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(256)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait
    });
    private readonly Task writer;
    private int warned;
    private long droppedCount;
    private int disposed;

    public long DroppedCount => Volatile.Read(ref droppedCount);

    public RetryFileLoggerProvider(string path, Action<string>? warningSink = null)
    {
        this.path = path;
        this.warningSink = warningSink ?? Console.Error.WriteLine;
        writer = Task.Run(WriteLoopAsync);
    }

    public ILogger CreateLogger(string categoryName) => new RetryLogger(this, categoryName);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        queue.Writer.TryComplete();
        try { if (!writer.Wait(TimeSpan.FromSeconds(2))) RecordDrop("shutdown_timeout"); }
        catch (AggregateException) { RecordDrop("shutdown_timeout"); }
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
            if (bytes.Length > MaxLineBytes) { RecordDrop("oversized"); return; }
            if (!queue.Writer.TryWrite(bytes)) RecordDrop("queue_full");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            RecordDrop("serialization_error");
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
                if (stream.Length + bytes.Length > MaxFileBytes) { RecordDrop("file_limit"); continue; }
                await stream.WriteAsync(bytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                RecordDrop("io_error");
            }
        }
    }

    private void RecordDrop(string reason)
    {
        var total = Interlocked.Increment(ref droppedCount);
        DocMindTelemetry.RetryLogDropped.Add(1, new KeyValuePair<string, object?>("reason", reason));
        if (Interlocked.Exchange(ref warned, 1) != 0) return;
        try
        {
            warningSink(JsonSerializer.Serialize(new
            {
                @event = "retry_log_dropped",
                reason,
                droppedCount = total
            }));
        }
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
