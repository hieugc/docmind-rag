using System.Diagnostics;
using DocMind.Application.Abstractions;
using DocMind.Domain.Models;
using Microsoft.Extensions.AI;

namespace DocMind.Application.Services;

public sealed class RetrievalEvaluator(
    IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
    IDocumentStore store,
    IReranker reranker)
{
    public async Task<EvalReport> EvaluateAsync(
        IReadOnlyList<EvalQuery> queries,
        int topK = 5,
        CancellationToken ct = default)
    {
        var cases = new List<EvalCaseResult>(queries.Count);
        var candidatePool = reranker.IsEnabled ? Math.Max(topK * 4, 20) : topK;

        foreach (var item in queries)
        {
            var queryEmbedding = await embeddingGenerator.GenerateVectorAsync(item.Query, cancellationToken: ct);
            var sw = Stopwatch.StartNew();
            var rawHits = await store.HybridSearchAsync(item.Query, queryEmbedding.ToArray(), candidatePool, null, null, null, ct);
            var reranked = await reranker.RerankAsync(item.Query, rawHits, topK, ct);
            sw.Stop();

            var hits = reranked.Results;
            var rank = FindFirstMatchingRank(hits, item.ExpectedSourceFile, item.ExpectedKeywords);
            var hitAtK = rank > 0;
            var rr = hitAtK ? 1.0 / rank : 0.0;

            cases.Add(new EvalCaseResult(
                Query: item.Query,
                ExpectedSourceFile: item.ExpectedSourceFile,
                HitAtK: hitAtK,
                ReciprocalRank: Math.Round(rr, 4),
                RetrievalMs: sw.ElapsedMilliseconds,
                TopSources: hits.Select(h => h.FileName).Distinct().ToList()));
        }

        var recall = cases.Count == 0 ? 0 : cases.Count(c => c.HitAtK) / (double)cases.Count;
        var mrr = cases.Count == 0 ? 0 : cases.Average(c => c.ReciprocalRank);
        var avgMs = cases.Count == 0 ? 0 : cases.Average(c => c.RetrievalMs);

        return new EvalReport(
            TotalQueries: cases.Count,
            TopK: topK,
            RecallAtK: Math.Round(recall, 4),
            MeanReciprocalRank: Math.Round(mrr, 4),
            AvgRetrievalMs: Math.Round(avgMs, 2),
            Cases: cases);
    }

    private static int FindFirstMatchingRank(
        IReadOnlyList<RetrievalResult> hits,
        string expectedSourceFile,
        IReadOnlyList<string> expectedKeywords)
    {
        for (var i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            var fileMatches = hit.FileName.Contains(expectedSourceFile, StringComparison.OrdinalIgnoreCase);
            var keywordMatches = expectedKeywords.Count == 0 ||
                expectedKeywords.Any(k => hit.Content.Contains(k, StringComparison.OrdinalIgnoreCase));

            if (fileMatches && keywordMatches)
            {
                return i + 1;
            }
        }

        return 0;
    }
}
