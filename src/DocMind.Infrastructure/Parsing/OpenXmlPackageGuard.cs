using System.Buffers;
using System.IO.Compression;
using DocMind.Infrastructure.Options;

namespace DocMind.Infrastructure.Parsing;

internal sealed class OpenXmlPackageGuard(Stream stream, bool ownsStream) : IDisposable
{
    public Stream Stream { get; } = stream;

    public static async Task<OpenXmlPackageGuard> OpenAsync(Stream input, IngestionOptions limits, CancellationToken ct)
    {
        if (limits.MaxArchiveEntries <= 0 || limits.MaxDecompressedBytes <= 0
            || !double.IsFinite(limits.MaxArchiveCompressionRatio) || limits.MaxArchiveCompressionRatio < 1)
        {
            throw new InvalidOperationException("OpenXML package limits must be positive.");
        }

        var stream = input.CanSeek
            ? input
            : new FileStream(Path.Combine(Path.GetTempPath(), $"docmind-{Guid.NewGuid():N}.zip"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920,
                FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        var package = new OpenXmlPackageGuard(stream, ownsStream: !input.CanSeek);
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        var position = stream.Position;
        try
        {
            if (!input.CanSeek)
            {
                await CopyBoundedAsync(input, stream, buffer, limits.MaxFileSizeBytes, ct);
                stream.Position = position;
            }

            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            if (archive.Entries.Count > limits.MaxArchiveEntries)
                throw new InvalidDataException("OpenXML package exceeds the archive entry limit.");

            long total = 0;
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Length > limits.MaxDecompressedBytes - total
                    || entry.Length > entry.CompressedLength * limits.MaxArchiveCompressionRatio)
                {
                    throw new InvalidDataException("OpenXML package exceeds the archive expansion limit.");
                }

                using var expanded = entry.Open();
                var actual = await CopyBoundedAsync(expanded, Stream.Null, buffer, entry.Length, ct);
                if (actual != entry.Length)
                    throw new InvalidDataException("OpenXML package contains an inconsistent archive entry.");
                total += actual;
            }

            stream.Position = position;
            return package;
        }
        catch
        {
            package.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static async Task<long> CopyBoundedAsync(Stream input, Stream output, byte[] buffer, long limit, CancellationToken ct)
    {
        long total = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, ct)) > 0)
        {
            if (count > limit - total)
                throw new InvalidDataException("OpenXML package exceeds the archive expansion limit.");
            await output.WriteAsync(buffer.AsMemory(0, count), ct);
            total += count;
        }
        return total;
    }

    public void Dispose()
    {
        if (ownsStream) Stream.Dispose();
    }
}
