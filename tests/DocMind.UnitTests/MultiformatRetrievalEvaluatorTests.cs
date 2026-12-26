using System.Reflection;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using Microsoft.Extensions.AI;

namespace DocMind.UnitTests;

public sealed class MultiformatRetrievalEvaluatorTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IEnumerable<object[]> Cases()
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "multiformat-13-cases.json"));
        var cases = JsonSerializer.Deserialize<EvalQuery[]>(json, JsonOptions)
            ?? throw new InvalidDataException("Missing multiformat benchmark cases.");
        if (cases.Length != 13 || cases.Select(x => x.Query).Distinct().Count() != 13)
            throw new InvalidDataException("Expected the 13 distinct frozen benchmark queries.");
        return cases.Select((c, i) => new object[] { c.Query, c.ExpectedSourceFile, c.ExpectedKeywords.ToArray(), i % 3 });
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ScoresMatchingSourceAndEvidenceWithinTopThree(
        string question, string source, string[] keywords, int offset)
    {
        var notebook = Guid.NewGuid();
        var store = DispatchProxy.Create<IDocumentStore, SearchStub>();
        var stub = (SearchStub)(object)store;
        var distractors = new[]
        {
            Hit("unrelated.md", keywords[0]),
            Hit(source, "Evidence with no matching term."),
            Hit("wrong-document.pdf", "Other evidence."),
        };
        var match = Hit(source, string.Join(" / ", keywords));
        var hits = distractors.ToList();
        hits.Insert(offset, match);
        stub.Search = (query, k, scope, vectorOnly) =>
        {
            Assert.Equal(question, query);
            Assert.Equal(3, k);
            Assert.Equal(notebook, scope);
            // Return the tail too: the evaluator must enforce its requested cutoff.
            return vectorOnly ? [.. distractors, match] : hits;
        };

        var evaluator = new RetrievalEvaluator(new FixedEmbedding(), store, new NoOpReranker(), prompts: null!);
        var request = new[] { new EvalQuery(question, source, keywords) };
        var hybrid = await evaluator.EvaluateAsync(request, topK: 3, pipeline: EvaluationPipeline.HybridRrf, notebookId: notebook);
        var vector = await evaluator.EvaluateAsync(request, topK: 3, pipeline: EvaluationPipeline.VectorOnly, notebookId: notebook);

        var found = Assert.Single(hybrid.Cases);
        Assert.True(found.HitAtK);
        Assert.Equal(Math.Round(1d / (offset + 1), 4), found.ReciprocalRank);
        Assert.Equal(1d, hybrid.RecallAtK);
        var missed = Assert.Single(vector.Cases);
        Assert.False(missed.HitAtK);
        Assert.Equal(0d, missed.ReciprocalRank);
        Assert.Equal(0d, vector.RecallAtK);
        Assert.Null(found.FaithfulnessScore);
        Assert.Null(found.CitationAccuracy);
    }

    private static RetrievalResult Hit(string file, string text) =>
        new(Guid.NewGuid(), Guid.NewGuid(), file, 0, text, null, null, 0, 0, 0);

    public class SearchStub : DispatchProxy
    {
        public Func<string, int, Guid?, bool, IReadOnlyList<RetrievalResult>> Search { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IDocumentStore.HybridSearchAsync) || args is null)
                throw new NotSupportedException(targetMethod?.Name);
            return Task.FromResult(Search((string)args[0]!, (int)args[2]!, (Guid?)args[4], (bool)args[8]!));
        }
    }

    private sealed class FixedEmbedding : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var result = new GeneratedEmbeddings<Embedding<float>>();
            foreach (var _ in values) result.Add(new Embedding<float>(new[] { 1f, 0f }));
            return Task.FromResult(result);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
