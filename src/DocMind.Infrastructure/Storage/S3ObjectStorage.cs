using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using DocMind.Application.Abstractions;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Storage;

public sealed class S3ObjectStorage : IObjectStorage, IObjectStorageReadiness
{
    private const string ShaMetadata = "x-amz-meta-docmind-sha256";
    private readonly IAmazonS3 client;
    private readonly string _bucket;
    private readonly bool _disablePayloadSigning;

    public S3ObjectStorage(IAmazonS3 client, IOptions<ObjectStorageOptions> options, IOptions<AiOptions>? aiOptions = null)
    {
        this.client = client;
        _bucket = options.Value.Bucket ??
            throw new InvalidOperationException("Storage:Bucket is required for the S3 provider.");
        _disablePayloadSigning = options.Value.DisablePayloadSigning;
        LocalEndpointGuard.EnsureAllowedEndpoint(aiOptions?.Value.LocalOnly == true, "Storage (S3)", options.Value.ServiceUrl);
    }

    public async Task CheckReadinessAsync(CancellationToken ct = default)
    {
        await client.ListObjectsV2Async(new ListObjectsV2Request
        {
            BucketName = _bucket,
            MaxKeys = 1
        }, ct);
    }

    public async Task PutAsync(string key, Stream content, string contentType, string? sha256 = null, CancellationToken ct = default)
    {
        ObjectKeyValidation.Validate(key);
        var request = new PutObjectRequest
        {
            BucketName = _bucket, Key = key, InputStream = content, ContentType = contentType,
            AutoCloseStream = false, AutoResetStreamPosition = false,
            DisablePayloadSigning = _disablePayloadSigning
        };
        if (!string.IsNullOrEmpty(sha256)) request.Metadata[ShaMetadata] = sha256;
        await client.PutObjectAsync(request, ct);
    }

    public async Task<ObjectInfo?> GetInfoAsync(string key, CancellationToken ct = default)
    {
        ObjectKeyValidation.Validate(key);
        try
        {
            var response = await client.GetObjectMetadataAsync(_bucket, key, ct);
            var checksum = response.Metadata.Keys.Contains(ShaMetadata, StringComparer.OrdinalIgnoreCase)
                ? response.Metadata[ShaMetadata] : null;
            return new ObjectInfo(response.ContentLength, checksum);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<ObjectRead?> OpenReadAsync(string key, ObjectRange? range = null, CancellationToken ct = default)
    {
        ObjectKeyValidation.Validate(key);
        try
        {
            var response = await client.GetObjectAsync(new GetObjectRequest
            {
                BucketName = _bucket, Key = key,
                ByteRange = range is null ? null : new ByteRange(range.Offset, range.End)
            }, ct);
            return new ObjectRead(response.ResponseStream, response.ContentLength, response);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<string>> ListKeysAsync(string prefix, CancellationToken ct = default)
    {
        ObjectKeyValidation.Validate(prefix, isPrefix: true);
        var keys = new List<string>();
        var request = new ListObjectsV2Request { BucketName = _bucket, Prefix = prefix };
        do
        {
            var page = await client.ListObjectsV2Async(request, ct);
            if (page.S3Objects is not null) keys.AddRange(page.S3Objects.Select(item => item.Key));
            request.ContinuationToken = page.NextContinuationToken;
        }
        while (!string.IsNullOrEmpty(request.ContinuationToken));
        return keys;
    }

    public async Task DeleteAsync(string key, CancellationToken ct = default)
    {
        ObjectKeyValidation.Validate(key);
        await client.DeleteObjectAsync(_bucket, key, ct);
    }

    public async Task DeletePrefixAsync(string documentPrefix, CancellationToken ct = default)
    {
        ObjectKeyValidation.Validate(documentPrefix, isPrefix: true);
        var request = new ListObjectsV2Request { BucketName = _bucket, Prefix = documentPrefix };
        while (true)
        {
            var page = await client.ListObjectsV2Async(request, ct);
            if (page.S3Objects is not { Count: > 0 }) return;
            var keys = page.S3Objects.Select(item => new KeyVersion { Key = item.Key }).ToList();
            var result = await client.DeleteObjectsAsync(
                new DeleteObjectsRequest { BucketName = _bucket, Objects = keys, Quiet = true }, ct);
            if (result.DeleteErrors is { Count: > 0 })
                throw new IOException("The object store could not remove all objects in the document.");
        }
    }
}
