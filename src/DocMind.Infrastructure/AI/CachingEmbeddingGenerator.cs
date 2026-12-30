using System.Security.Cryptography;
using System.Text;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.AI;

public sealed class CachingEmbeddingGenerator(
    IEmbeddingGenerator<string, Embedding<float>> inner,
    ITenantContext tenantContext,
    IEmbeddingCacheStore cacheStore,
    IOptions<EmbeddingOptions> embeddingOptions,
    TimeProvider clock,
    ILogger<CachingEmbeddingGenerator>? logger,
    Func<CancellationToken, ValueTask<(string Provider, string Model, int Dimensions, bool IsMock)>> resolveTarget)
    : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
{
    public const string BypassPropertyKey = "docmind_bypass_cache";
    public const string CacheHitsPropertyKey = "docmind_cache_hits";

    private async Task<GeneratedEmbeddings<Embedding<float>>> InvokeWithRetryAsync(
        IReadOnlyList<string> inputs,
        EmbeddingGenerationOptions? options,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await base.GenerateAsync(inputs, options, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                && attempt < 3
                && RetryPolicy.IsRateLimitedOrOverloaded(ex))
            {
                await RetryPolicy.DelayRateLimitAsync(ex, attempt, clock, cancellationToken);
            }
        }
    }

    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var inputs = values as IReadOnlyList<string> ?? values.ToList();
        if (inputs.Count == 0)
            return new GeneratedEmbeddings<Embedding<float>>();

        if (options?.AdditionalProperties?.ContainsKey(BypassPropertyKey) == true || !embeddingOptions.Value.CacheEnabled)
            return await InvokeWithRetryAsync(inputs, options, cancellationToken);

        var target = await resolveTarget(cancellationToken);
        var tenantId = OcrIngestionScope.CurrentTenantId ?? tenantContext.TenantId;
        if (target.IsMock || tenantId == Guid.Empty)
            return await InvokeWithRetryAsync(inputs, options, cancellationToken);

        var ttlDays = Math.Clamp(embeddingOptions.Value.CacheTtlDays, 1, 3650);
        var now = clock.GetUtcNow();
        var cutoff = now - TimeSpan.FromDays(ttlDays);

        var hashes = new string[inputs.Count];
        var distinctHashes = new List<string>(inputs.Count);
        var seenHashes = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < inputs.Count; i++)
        {
            var hash = HashText(inputs[i]);
            hashes[i] = hash;
            if (seenHashes.Add(hash))
                distinctHashes.Add(hash);
        }

        IReadOnlyDictionary<string, float[]> cached;
        try
        {
            cached = await cacheStore.GetManyAsync(
                tenantId, distinctHashes, target.Provider, target.Model, target.Dimensions, cutoff, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "Embedding cache lookup failed ({FailureType}); continuing with upstream call.", ex.GetType().Name);
            return await InvokeWithRetryAsync(inputs, options, cancellationToken);
        }

        var missTexts = new List<string>();
        var missHashes = new List<string>();
        var queuedMiss = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < inputs.Count; i++)
        {
            var hash = hashes[i];
            if (cached.ContainsKey(hash) || !queuedMiss.Add(hash))
                continue;
            missTexts.Add(inputs[i]);
            missHashes.Add(hash);
        }

        var generatedByHash = new Dictionary<string, float[]>(missHashes.Count, StringComparer.Ordinal);
        UsageDetails? upstreamUsage = null;
        if (missTexts.Count > 0)
        {
            var upstream = await InvokeWithRetryAsync(missTexts, options, cancellationToken);
            if (upstream.Count != missTexts.Count)
                throw new InvalidDataException($"Embedding generator returned {upstream.Count} vectors for {missTexts.Count} inputs.");

            upstreamUsage = upstream.Usage;
            var toPersist = new List<EmbeddingCacheEntry>(missTexts.Count);
            for (var i = 0; i < missTexts.Count; i++)
            {
                var vec = upstream[i].Vector.ToArray();
                if (vec.Length == 0 || vec.Any(v => !float.IsFinite(v)))
                    throw new InvalidDataException("Embedding generator returned an empty or non-finite vector.");

                generatedByHash[missHashes[i]] = vec;
                toPersist.Add(new EmbeddingCacheEntry
                {
                    TenantId = tenantId,
                    TextHash = missHashes[i],
                    Provider = target.Provider,
                    Model = target.Model,
                    Dimensions = vec.Length,
                    Embedding = vec,
                    CreatedAtUtc = now,
                    LastAccessedAtUtc = now
                });
            }

            try
            {
                await cacheStore.SetManyAsync(tenantId, toPersist, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger?.LogWarning(ex, "Embedding cache write failed ({FailureType}); returning generated vectors.", ex.GetType().Name);
            }
        }

        var result = new GeneratedEmbeddings<Embedding<float>>();
        var cacheHits = 0;
        foreach (var hash in hashes)
        {
            if (cached.TryGetValue(hash, out var hit))
            {
                cacheHits++;
                result.Add(new Embedding<float>(hit));
            }
            else
            {
                result.Add(new Embedding<float>(generatedByHash[hash]));
            }
        }
        result.AdditionalProperties ??= new AdditionalPropertiesDictionary();
        result.AdditionalProperties[CacheHitsPropertyKey] = cacheHits;

        if (upstreamUsage is not null)
            result.Usage = upstreamUsage;

        return result;
    }

    internal static string HashText(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
