using System.Threading.Channels;

namespace DocMind.Application.Services;

public sealed record QueuedIngestionItem(Guid JobId, Guid TenantId);

public sealed class IngestionQueue
{
    private readonly Channel<QueuedIngestionItem> _channel;

    public IngestionQueue(int capacity = 100)
    {
        _channel = Channel.CreateBounded<QueuedIngestionItem>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    }

    public ValueTask EnqueueAsync(QueuedIngestionItem item, CancellationToken ct = default)
        => _channel.Writer.WriteAsync(item, ct);

    public IAsyncEnumerable<QueuedIngestionItem> ReadAllAsync(CancellationToken ct = default)
        => _channel.Reader.ReadAllAsync(ct);
}
