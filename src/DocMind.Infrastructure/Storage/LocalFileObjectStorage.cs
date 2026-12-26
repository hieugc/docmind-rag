using DocMind.Application.Abstractions;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Storage;

public sealed class LocalFileObjectStorage(IOptions<ObjectStorageOptions> options) : IObjectStorage, IObjectStorageReadiness
{
    private readonly string _root = Path.GetFullPath(options.Value.LocalRoot);

    public async Task CheckReadinessAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_root);
        var probePath = Path.Combine(_root, $".health-probe-{Guid.NewGuid():N}");
        try
        {
            await File.WriteAllBytesAsync(probePath, [1], ct);
            _ = await File.ReadAllBytesAsync(probePath, ct);
        }
        finally
        {
            if (File.Exists(probePath))
                File.Delete(probePath);
        }
    }

    public async Task PutAsync(string key, Stream content, string contentType, string? sha256 = null, CancellationToken ct = default)
    {
        var path = ResolvePath(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + $".{Guid.NewGuid():N}.upload";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await content.CopyToAsync(output, ct);
                await output.FlushAsync(ct);
                output.Flush(flushToDisk: true);
            }

            ct.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public Task<ObjectInfo?> GetInfoAsync(string key, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var info = new FileInfo(ResolvePath(key));
        return Task.FromResult<ObjectInfo?>(info.Exists ? new ObjectInfo(info.Length) : null);
    }

    public Task<ObjectRead?> OpenReadAsync(string key, ObjectRange? range = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var path = ResolvePath(key);
        try
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (range is null) return Task.FromResult<ObjectRead?>(new ObjectRead(stream, stream.Length));
            if (range.Offset < 0 || range.Length < 1 || range.Offset > stream.Length - range.Length)
            {
                stream.Dispose();
                throw new ArgumentOutOfRangeException(nameof(range));
            }

            stream.Seek(range.Offset, SeekOrigin.Begin);
            return Task.FromResult<ObjectRead?>(new ObjectRead(new BoundedReadStream(stream, range.Length), range.Length));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Task.FromResult<ObjectRead?>(null);
        }
    }

    public Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ObjectKeyValidation.Validate(prefix, isPrefix: true);
        var directory = ResolvePath(prefix[..^1]);
        if (!Directory.Exists(directory)) return Task.FromResult<IReadOnlyList<string>>([]);
        return Task.FromResult<IReadOnlyList<string>>(Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(_root, path).Replace(Path.DirectorySeparatorChar, '/')).ToArray());
    }

    public Task DeleteAsync(string key, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            File.Delete(ResolvePath(key));
        }
        catch (DirectoryNotFoundException)
        {
        }
        return Task.CompletedTask;
    }

    public Task DeletePrefixAsync(string documentPrefix, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ObjectKeyValidation.Validate(documentPrefix, isPrefix: true);
        var path = ResolvePath(documentPrefix[..^1]);
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
        return Task.CompletedTask;
    }

    private string ResolvePath(string key)
    {
        ObjectKeyValidation.Validate(key);
        return Path.Combine(_root, key.Replace('/', Path.DirectorySeparatorChar));
    }

    private sealed class BoundedReadStream(Stream source, long length) : Stream
    {
        private long _remaining = length;
        private readonly long _length = length;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position { get => _length - _remaining; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var read = source.Read(buffer[..(int)Math.Min(buffer.Length, _remaining)]);
            _remaining -= read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await source.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _remaining)], cancellationToken);
            _remaining -= read;
            return read;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) source.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await source.DisposeAsync();
            GC.SuppressFinalize(this);
        }
    }
}
