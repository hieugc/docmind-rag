using DocMind.Application.Services;
using Microsoft.Extensions.AI;

namespace DocMind.Application.Abstractions;

/// <summary>
/// A concrete embedding generator, model signature, and batch policy locked for a single ingestion or background job.
/// </summary>
public sealed record PinnedEmbeddingTarget(
    IEmbeddingGenerator<string, Embedding<float>> Generator,
    string Signature,
    EmbeddingPolicy Policy);

/// <summary>
/// Resolves and locks one concrete embedding model for a job so mid-job settings updates cannot mix vector spaces
/// or persist chunks under a mismatched EmbeddingSignature.
/// </summary>
public interface IEmbeddingTargetResolver
{
    ValueTask<PinnedEmbeddingTarget> PinAsync(CancellationToken ct = default);
}
