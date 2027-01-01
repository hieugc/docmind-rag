using System.Diagnostics;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.Extensions.AI;

namespace DocMind.Application.Services;

public sealed record EvalCaseProgress(int Completed, int Total, EvalCaseResult Case);

public sealed class EvalExecutionGate : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    public bool TryEnter() => _gate.Wait(0);
    public void Release() => _gate.Release();
    public void Dispose() => _gate.Dispose();
}

public sealed class RetrievalEvaluator(
    IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
    IDocumentStore store,
    IReranker reranker,
    PromptSession prompts,
    IChatClient? chat = null,
    IGroundingJudge? groundingJudge = null,
    RagChatService? rag = null,
    RagContextPolicy? ragPolicy = null,
    TimeProvider? timeProvider = null)
{
    public async Task<EvalReport> EvaluateAsync(
        IReadOnlyList<EvalQuery> queries,
        int topK = 5,
        CancellationToken ct = default,
        EvaluationPipeline pipeline = EvaluationPipeline.Default,
        Guid? notebookId = null,
        Func<EvalCaseProgress, CancellationToken, ValueTask>? onProgress = null)
    {
        var cases = new List<EvalCaseResult>(queries.Count);
        var candidatePool = reranker.IsEnabled ? Math.Max(topK * 4, 20) : topK;

        var scope = new RetrievalScope(notebookId, null, null, null);
        var needsMetadata = pipeline == EvaluationPipeline.FullPipeline && rag is not null
            || queries.Any(q => q.RequiredSources is { Count: > 0 });
        IReadOnlyList<KnowledgeDocument> documents = needsMetadata ? await store.ListAsync(notebookId, ct) : [];
        var versions = RetrievalEvaluation.Versions(documents);

        foreach (var item in queries)
        {
            var trace = new RetrievalTrace();
            IReadOnlyList<TruncatedSourceNotice> truncated = [];
            IReadOnlyList<string> missing = [];
            IReadOnlyList<RetrievalResult> evidence;
            long retrievalMs;
            bool rerankedCase;
            bool fallbackCase;
            bool abstainedCase = false;
            double? topRerankScore = null;
            int filteredByCutoffCount = 0;
            string? tier = null;
            string? precomputedAnswer = null;
            string? tableCalculation = null;
            EvidenceAssessment? evidenceAssessment = null;

            if (rag is not null && pipeline == EvaluationPipeline.FullPipeline)
            {
                var full = await rag.EvaluateFullPipelineAsync(item.Query, scope, topK, trace, ct, documents);
                evidence = RagChatService.PromptEvidence(full.Hits, full.SummaryOnly);
                truncated = RagChatService.TruncatedSources(documents, scope, evidence);
                missing = full.Missing;
                retrievalMs = full.Metrics.RetrievalMs;
                rerankedCase = full.Metrics.Reranked;
                fallbackCase = full.Metrics.RerankFallback;
                abstainedCase = full.Metrics.Abstained;
                topRerankScore = full.Metrics.TopRerankScore;
                filteredByCutoffCount = full.Metrics.FilteredByCutoffCount;
                tier = full.Tier;
                precomputedAnswer = full.Exact?.Text;
                tableCalculation = full.TableCalculation;
                evidenceAssessment = full.EvidenceAssessment;
            }
            else if (rag is not null)
            {
                var retrieved = await rag.RetrieveAsync(item.Query, scope, topK, ct, pipeline);
                evidence = retrieved.Hits;
                trace.Record("search_documents", evidence, retrieved.Ranked);
                retrievalMs = retrieved.Metrics.RetrievalMs;
                rerankedCase = retrieved.Metrics.Reranked;
                fallbackCase = retrieved.Metrics.RerankFallback;
                abstainedCase = retrieved.Metrics.Abstained;
                topRerankScore = retrieved.Metrics.TopRerankScore;
                filteredByCutoffCount = retrieved.Metrics.FilteredByCutoffCount;
            }
            else
            {
                var queryEmbedding = await embeddingGenerator.GenerateVectorAsync(item.Query, cancellationToken: ct);
                var sw = Stopwatch.StartNew();
                var rawHits = await store.HybridSearchAsync(item.Query, queryEmbedding.ToArray(), candidatePool, notebookId: notebookId,
                    ct: ct, vectorOnly: pipeline == EvaluationPipeline.VectorOnly);
                var reranked = pipeline is EvaluationPipeline.Default or EvaluationPipeline.TreeRerank
                    ? await reranker.RerankAsync(item.Query, rawHits, topK, ct)
                    : new RerankOutcome(rawHits.Take(topK).ToArray(), 0, false, false);
                evidence = reranked.Results;
                trace.Record("search_documents", evidence, reranked.Results);
                retrievalMs = sw.ElapsedMilliseconds;
                rerankedCase = reranked.Reranked;
                fallbackCase = reranked.FallbackUsed;
                abstainedCase = reranked.CutoffApplied && evidence.Count == 0;
                topRerankScore = reranked.TopScore;
                filteredByCutoffCount = reranked.FilteredCount;
            }

            GroundingEvaluation? evaluation = null;
            double? answerRelevancy = null;
            string? evaluatedAnswer = precomputedAnswer;
            if (abstainedCase)
            {
                evaluation = new GroundingEvaluation(null, GroundingStatuses.Refusal);
                evaluatedAnswer = RagChatService.BuildDeterministicAbstentionMessage(item.Query, truncated);
            }
            else if (precomputedAnswer is not null)
            {
                if (groundingJudge is not null)
                {
                    try
                    {
                        evaluation = await groundingJudge.JudgeDetailedAsync(item.Query, precomputedAnswer, evidence, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        Activity.Current?.AddEvent(new("evaluation.grounding.unavailable"));
                        evaluation = new GroundingEvaluation(null, GroundingStatuses.Unavailable);
                    }
                }
            }
            else if (chat is not null && groundingJudge is not null)
            {
                var answerTimeoutMs = Math.Clamp(ragPolicy?.EvaluationAnswerTimeoutMs ?? 60_000, 1_000, 600_000);
                using var answerDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                answerDeadline.CancelAfter(TimeSpan.FromMilliseconds(answerTimeoutMs));
                string? rawAnswer = null;
                try
                {
                    var prompt = await prompts.GetAsync("chat.answer", answerDeadline.Token);
                    var chatOptions = new ChatOptions { MaxOutputTokens = Math.Clamp(ragPolicy?.EvaluationMaxOutputTokens ?? 1200, 128, 8192) };
                    for (var rateAttempt = 1; ; rateAttempt++)
                    {
                        try
                        {
                            var response = await chat.GetResponseAsync(
                                RagChatService.BuildMessages(prompt.Body, item.Query, [], evidence, truncated, missing, tableCalculation, evidenceAssessment),
                                chatOptions, answerDeadline.Token);
                            rawAnswer = response.Text ?? "";
                            break;
                        }
                        catch (Exception ex) when (!answerDeadline.IsCancellationRequested && rateAttempt <= 5 && RetryPolicy.IsRateLimitedOrOverloaded(ex))
                        {
                            await RetryPolicy.DelayRateLimitAsync(ex, rateAttempt, timeProvider, answerDeadline.Token);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            Activity.Current?.AddEvent(new("evaluation.grounding.unavailable"));
                            evaluation = new GroundingEvaluation(null, GroundingStatuses.Unavailable);
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    Activity.Current?.AddEvent(new("evaluation.answer.timeout"));
                    evaluation = new GroundingEvaluation(null, GroundingStatuses.AnswerTimeout);
                }

                if (rawAnswer is not null)
                {
                    evaluatedAnswer = rawAnswer;
                    try
                    {
                        evaluation = await groundingJudge.JudgeDetailedAsync(item.Query, rawAnswer, evidence, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        Activity.Current?.AddEvent(new("evaluation.grounding.unavailable"));
                        evaluation = new GroundingEvaluation(null, GroundingStatuses.Unavailable);
                    }
                }
            }

            if (groundingJudge is not null && evaluatedAnswer is not null)
            {
                try
                {
                    answerRelevancy = await groundingJudge.JudgeAnswerRelevancyAsync(item.Query, evaluatedAnswer, item.ExpectRefusal, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    answerRelevancy = null;
                }
            }

            bool? refused = evaluation?.Status switch
            {
                GroundingStatuses.Refusal when evaluatedAnswer is { Length: > 0 and <= 12000 } => true,
                GroundingStatuses.Scored or GroundingStatuses.NoClaims => false,
                _ => null
            };
            var measured = new RetrievalEvaluation(item, topK, versions).Score(trace, evidence, refused);
            var scores = evaluation?.Scores;
            var caseResult = new EvalCaseResult(
                Query: item.Query,
                ExpectedSourceFile: item.ExpectedSourceFile,
                HitAtK: measured.Ranking?.HitAtK ?? false,
                ReciprocalRank: Math.Round(measured.Ranking?.RrAtK ?? 0, 4),
                RetrievalMs: retrievalMs,
                TopSources: trace.Direct(topK)?.Select(h => h.FileName).Distinct().ToList() ?? [],
                FaithfulnessScore: scores?.FaithfulnessScore,
                CitationAccuracy: scores?.CitationAccuracy,
                Reranked: rerankedCase,
                RerankFallback: fallbackCase,
                GroundingStatus: evaluation?.Status,
                ClaimCount: evaluation?.ClaimCount,
                CitationCount: evaluation?.CitationCount,
                CitationRecall: evaluation?.CitationRecall,
                OutOfRangeCitationsCount: evaluation?.OutOfRangeCitationsCount,
                TopRerankScore: topRerankScore,
                Abstained: abstainedCase,
                FilteredByCutoffCount: filteredByCutoffCount > 0 ? filteredByCutoffCount : null,
                Tier: tier,
                AnswerRelevancy: answerRelevancy,
                Retrieval: measured);
            cases.Add(caseResult);
            if (onProgress is not null)
                await onProgress(new EvalCaseProgress(cases.Count, queries.Count, caseResult), ct);
        }

        var summary = RetrievalEvaluation.Summarize(cases);
        var avgMs = cases.Count == 0 ? 0 : cases.Average(c => c.RetrievalMs);
        var judgedCases = cases.Count(c => c.FaithfulnessScore.HasValue && c.CitationAccuracy.HasValue);
        var judgeCoverage = cases.Count == 0 ? 0.0 : Math.Round(judgedCases / (double)cases.Count, 4);

        return new EvalReport(
            TotalQueries: cases.Count,
            TopK: topK,
            RecallAtK: summary.RecallAtK.Value ?? 0,
            MeanReciprocalRank: summary.MrrAtK.Value ?? 0,
            AvgRetrievalMs: Math.Round(avgMs, 2),
            Cases: cases,
            FaithfulnessScore: cases.Average(c => c.FaithfulnessScore),
            CitationAccuracy: cases.Average(c => c.CitationAccuracy),
            Pipeline: pipeline.ToString(),
            RerankedCases: cases.Count(c => c.Reranked),
            RerankFallbackCases: cases.Count(c => c.RerankFallback),
            JudgedCases: judgedCases,
            JudgeCoverage: judgeCoverage,
            CitationRecall: cases.Average(c => c.CitationRecall),
            AnswerRelevancy: cases.Average(c => c.AnswerRelevancy),
            Retrieval: summary);
    }
}
