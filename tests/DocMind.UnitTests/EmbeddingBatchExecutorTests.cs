using DocMind.Application.Services;
using Microsoft.Extensions.AI;

namespace DocMind.UnitTests;

public sealed class EmbeddingBatchExecutorTests
{
    [Fact]
    public async Task GenerateInBatchesAsync_EmptyInput_MakesZeroProviderCalls()
    {
        var fake = new ScriptedEmbeddingGenerator();

        var vectors = await EmbeddingBatchExecutor.GenerateInBatchesAsync(fake, [], policy: null);

        Assert.Empty(vectors);
        Assert.Empty(fake.Batches);
    }

    [Fact]
    public async Task GenerateInBatchesAsync_SplitsByMaxBatchTokens_AndPreservesVectorOrder()
    {
        var fake = new ScriptedEmbeddingGenerator();
        var policy = new EmbeddingPolicy(
            ContextualPrefix: true,
            MaxBatchInputs: 10,
            MaxBatchTokens: 1_000,
            MaxInputTokens: 700);

        // Each input is 1,800 ASCII chars -> 600 estimated tokens; two items (1,200) exceed MaxBatchTokens (1,000).
        string[] inputs =
        [
            new string('a', 1_800),
            new string('b', 1_800),
            new string('c', 1_800)
        ];

        var vectors = await EmbeddingBatchExecutor.GenerateInBatchesAsync(fake, inputs, policy);

        Assert.Equal(3, fake.Batches.Count);
        Assert.All(fake.Batches, batch => Assert.Single(batch));
        Assert.Equal([1f, 0f], vectors[0]);
        Assert.Equal([2f, 0f], vectors[1]);
        Assert.Equal([3f, 0f], vectors[2]);
    }

    [Fact]
    public void PrepareInput_CountsNonAsciiConservatively_AndNeverSplitsSurrogatePairs()
    {
        var cjkAndEmoji = new string('日', 1_000) + "😀" + "tail";

        var (prepared, estimated) = EmbeddingBatchExecutor.PrepareInput(cjkAndEmoji, maxInputTokens: 1_001);

        Assert.Equal(1_000, prepared.Length);
        Assert.False(char.IsHighSurrogate(prepared[^1]));
        Assert.Equal(1_000, estimated);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task GenerateInBatchesAsync_RejectsCountMismatchAndNonFiniteVectors(bool dropVector, bool injectNaN)
    {
        var fake = new ScriptedEmbeddingGenerator
        {
            DropSecondVector = dropVector,
            InjectNaN = injectNaN
        };

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            EmbeddingBatchExecutor.GenerateInBatchesAsync(fake, ["one", "two"], policy: null));
    }

    private sealed class ScriptedEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        private int _counter;
        public List<string[]> Batches { get; } = [];
        public bool DropSecondVector { get; init; }
        public bool InjectNaN { get; init; }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var items = values.ToArray();
            Batches.Add(items);

            var result = new GeneratedEmbeddings<Embedding<float>>();
            for (var i = 0; i < items.Length; i++)
            {
                if (DropSecondVector && i == 1) continue;
                var ordinal = ++_counter;
                var v = InjectNaN ? new[] { float.NaN, 0f } : new[] { (float)ordinal, 0f };
                result.Add(new Embedding<float>(v));
            }
            return Task.FromResult(result);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
