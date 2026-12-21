namespace DocMind.Application.Abstractions;

public sealed record ObjectInfo(long Length, string? Sha256 = null);
public sealed record ObjectRange(long Offset, long Length)
{
    public long End => checked(Offset + Length - 1);
}

public sealed class ObjectRead(Stream stream, long length, IDisposable? owner = null) : IAsyncDisposable
{
    public Stream Stream { get; } = stream;
    public long Length { get; } = length;

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Stream.DisposeAsync();
        }
        finally
        {
            owner?.Dispose();
        }
    }
}

public interface IObjectStorage
{
    Task PutAsync(string key, Stream content, string contentType, string? sha256 = null, CancellationToken ct = default);
    Task<ObjectInfo?> GetInfoAsync(string key, CancellationToken ct = default);
    Task<ObjectRead?> OpenReadAsync(string key, ObjectRange? range = null, CancellationToken ct = default);
    Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken ct = default);
    Task DeleteAsync(string key, CancellationToken ct = default);
    Task DeletePrefixAsync(string documentPrefix, CancellationToken ct = default);
}
