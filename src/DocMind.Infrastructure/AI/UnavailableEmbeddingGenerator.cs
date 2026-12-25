using Microsoft.Extensions.AI;

namespace DocMind.Infrastructure.AI;

internal sealed class UnavailableEmbeddingGenerator(string reason) : IEmbeddingGenerator<string, Embedding<float>>
{
    public EmbeddingGeneratorMetadata Metadata { get; } = new("Unavailable");

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
        => throw new InvalidOperationException(reason);

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(IEmbeddingGenerator<string, Embedding<float>>) ? this : null;

    public void Dispose()
    {
    }
}
