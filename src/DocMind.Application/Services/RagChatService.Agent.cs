using System.Diagnostics;
using DocMind.Application.Abstractions;
using DocMind.Domain.Models;

namespace DocMind.Application.Services;

public sealed partial class RagChatService
{
    internal sealed record FullPipelineEvalOutcome(
        IReadOnlyList<RetrievalResult> Hits,
        RetrievalMetrics Metrics,
        string Tier,
        StructuredTableAnswer? Exact,
        string? TableCalculation,
        IReadOnlyList<string> Missing);

    internal async Task<FullPipelineEvalOutcome> EvaluateFullPipelineAsync(
        string query, RetrievalScope scope, int topK, CancellationToken ct)
    {
        var (fullBudget, _) = ragPolicy is null
            ? (0, (int?)null)
            : await ragPolicy.ResolveRuntimeBudgetAsync(ct);
        var collected = await CollectAsync(query, scope, topK, fullBudget, ct);
        var tier = collected.Exact is not null
            ? "ExactTable"
            : collected.Metrics.FullContextUsed
                ? "FullContext"
                : "AgentRetrieval";
        return new FullPipelineEvalOutcome(
            collected.Hits, collected.Metrics, tier, collected.Exact, collected.TableCalculation, collected.Missing);
    }

    private sealed record Collected(IReadOnlyList<RetrievalResult> Hits, RetrievalMetrics Metrics,
        StructuredTableAnswer? Exact, IReadOnlyList<string> Missing, string? TableCalculation, bool SummaryOnly = false);

    private async Task<Collected> CollectAsync(string query, RetrievalScope scope, int topK, int fullBudget, CancellationToken ct)
    {
        using var activity = DocMindTelemetry.ActivitySource.StartActivity("retrieval.agent");
        var watch = Stopwatch.StartNew();
        var catalog = store as IAgentDocumentStore;
        var intent = NotebookIntent.Ordinary;
        if (catalog is not null && IsNotebookOverviewQuery(query))
        {
            // Check names outside the planner's 20-file window before taking the inventory shortcut.
            intent = NotebookOverviewPolicy.ClassifyOverview(query, await catalog.SourcesAsync(scope, ct));
            if (intent == NotebookIntent.Inventory)
            {
                var overview = await ReadOverviewAsync(query, scope, catalog, OverviewMode.Inventory, ct);
                var inventory = overview.Metrics with { RetrievalMs = watch.ElapsedMilliseconds, ContextStrategy = "Overview" };
                RecordCoverage(activity, inventory, overview.Hits.Count, 0);
                return new(overview.Hits, inventory, null, [], null, SummaryOnly: true);
            }
        }

        var plannerEnabled = agentPlanner is not null && await agentPlanner.IsEnabledAsync(ct);
        var plannerSources = catalog is null ? [] : await catalog.PlannerSourcesAsync(scope, ct);
        var planned = !plannerEnabled ? new AgentPlan([])
            : await agentPlanner!.PlanAsync(query, plannerSources, ct);
        var automatic = planned.Steps.Count == 0;
        var plan = NormalizeSteps(planned.Steps, intent);
        var hits = new List<RetrievalResult>();
        var expected = new Dictionary<Guid, string>();
        var metrics = new RetrievalMetrics(0, 0, 0, "");
        StructuredTableAnswer? exact = null;
        var searched = false;
        var usedOverview = false;
        var usedSearch = false;
        string? tableCalculation = null;

        // When the scope has spreadsheets/tables and the planner omitted query_tables (on non-overview
        // queries), probe table calculation outside the 3-step search cap so planner steps are never dropped.
        if (!automatic && intent == NotebookIntent.Ordinary && tableQuery is not null
            && !plan.Any(s => s.Tool == "query_tables")
            && plannerSources.Any(s => s.HasTables))
        {
            using var autoTable = DocMindTelemetry.ActivitySource.StartActivity("retrieval.query_tables.auto");
            var autoExact = await tableQuery.TryAnswerAsync(query, scope, ct);
            if (autoExact is not null)
            {
                exact = autoExact;
                hits.AddRange(autoExact.Evidence);
            }
        }

        // Keep table citations first, because the deterministic calculator has already numbered them.
        foreach (var step in plan.OrderByDescending(s => s.Tool == "query_tables").Take(3))
        {
            ct.ThrowIfCancellationRequested();
            using var tool = DocMindTelemetry.ActivitySource.StartActivity("retrieval." + step.Tool);
            var target = catalog is null ? scope : await ResolveToolScopeAsync(step, scope, catalog, expected, ct);
            if (target is null) continue;

            if (step.Tool == "query_tables")
            {
                if (tableQuery is null || exact is not null) continue;
                var tableInput = step.Query ?? query;
                if (step.Query is not null && !string.Equals(step.Query, query, StringComparison.Ordinal)
                    && QuoteCurrencyConversion.ParseInstruction(step.Query) is not null)
                    tableInput = query;
                exact = await tableQuery.TryAnswerAsync(tableInput, target, ct);
                if (exact is null) continue;
                hits.AddRange(exact.Evidence);
                if (automatic && intent == NotebookIntent.Ordinary) break;
            }
            else if (step.Tool == "get_document_overview" && catalog is not null)
            {
                var overview = await ReadOverviewAsync(query, target, catalog, OverviewMode.Planned, ct);
                metrics = MergeMetrics(metrics, overview.Metrics);
                searched = true;
                usedOverview = true;
                hits = MergeSummaries(hits, overview.Hits).ToList();
            }
            else
            {
                usedSearch = true;
                await SearchAsync(step, target);
                if (automatic && !metrics.FullContextUsed && !metrics.Abstained && !reranker.IsEnabled &&
                    catalog is not null && treeStore is not null && target.NodeIds is not { Count: > 0 })
                {
                    var summaries = await catalog.OverviewAsync(target, ct);
                    var matched = hits.Select(h => h.DocumentId).ToHashSet();
                    hits = MergeSummaries(hits, summaries.Where(h => h.ContextExcerpt is not null
                        && (matched.Count == 0 || matched.Contains(h.DocumentId))).ToArray()).ToList();
                }
            }
        }
        if (!searched && exact is null)
        {
            usedSearch = true;
            await SearchAsync(new("search_documents"), scope);
        }
        if (searched && exact is not null)
        {
            tableCalculation = exact.Text;
            exact = null;
        }

        var requireCoverage = planned.RequireCoverage && expected.Count > 1;
        var missing = requireCoverage ? expected.Keys.Except(hits.Select(h => h.DocumentId)).ToArray() : [];
        var repairCoverage = requireCoverage && missing.Length > 0 && !(metrics.Abstained && hits.Count == 0);
        var repairZeroHits = !requireCoverage && hits.Count == 0 && exact is null;
        if (plannerEnabled && (repairCoverage || repairZeroHits))
        {
            using var repair = DocMindTelemetry.ActivitySource.StartActivity("retrieval.crag");
            var names = repairCoverage ? missing.Select(id => expected[id]).ToArray() : [];
            var retry = await agentPlanner!.RewriteAsync(query, names, ct);
            if (retry is not null)
            {
                // Rebuild from the caller's scope, never the last planner step's filter.
                var narrowed = repairCoverage ? scope with { DocumentIds = missing, DocumentId = null } : scope;
                var recovered = await RetrieveAsync(retry, narrowed, repairCoverage ? Math.Min(missing.Length, 15) : topK, ct);
                AddUnique(repairCoverage ? recovered.Hits.Where(h => missing.Contains(h.DocumentId)).ToArray() : recovered.Hits);
                metrics = MergeMetrics(metrics, recovered.Metrics);
                missing = missing.Except(hits.Select(h => h.DocumentId)).ToArray();
            }
        }
        metrics = CompleteMetrics(metrics, watch.ElapsedMilliseconds, hits.Count,
            exact is not null || tableCalculation is not null, usedOverview, usedSearch);
        RecordCoverage(activity, metrics, hits.Select(h => h.DocumentId).Distinct().Count(), missing.Length);
        return new(hits, metrics, exact, missing.Select(id => expected[id]).ToArray(), tableCalculation);

        async Task SearchAsync(AgentStep step, RetrievalScope target)
        {
            searched = true;
            if (fullBudget > 0 && await store.TryGetScopedFullContextAsync(target, fullBudget, ct) is { } full)
            {
                AddUnique(full);
                metrics = metrics with { FullContextUsed = true };
                return;
            }
            var queries = step.Queries is { Length: > 0 } ? step.Queries.Distinct().ToArray() : [step.Query ?? query];
            if (queries.Length == 1)
            {
                var splitCodes = ExtractDistinctIdentifierQueries(queries[0]);
                if (splitCodes.Length >= 2)
                    queries = splitCodes;
            }
            if (queries.Length == 1)
            {
                var found = await RetrieveAsync(queries[0], target, topK, ct);
                AddUnique(found.Hits);
                metrics = MergeMetrics(metrics, found.Metrics);
                return;
            }

            var branchHits = new List<IReadOnlyList<RetrievalResult>>(queries.Length);
            if (parallel is not null)
            {
                var branches = await Task.WhenAll(queries.Select(q => parallel.SearchAsync(q, target, topK, ct)));
                foreach (var branch in branches)
                {
                    branchHits.Add(branch.Hits);
                    metrics = MergeMetrics(metrics, branch.Metrics);
                }
            }
            else
            {
                foreach (var q in queries)
                {
                    var found = await RetrieveAsync(q, target, topK, ct);
                    branchHits.Add(found.Hits);
                    metrics = MergeMetrics(metrics, found.Metrics);
                }
            }
            var fused = FuseMultiBranchHits(branchHits, topK);
            AddUnique(await ExpandFusedTablesAsync(fused, hits, target, topK, fullBudget, ct));
        }

        void AddUnique(IReadOnlyList<RetrievalResult> results)
        {
            var seen = hits.Select(h => h.ChunkId).ToHashSet();
            hits.AddRange(results.Where(h => seen.Add(h.ChunkId)));
        }
    }

    private static IReadOnlyList<AgentStep> NormalizeSteps(IReadOnlyList<AgentStep> steps, NotebookIntent intent)
    {
        if (steps.Count == 0)
            return intent switch
            {
                NotebookIntent.NamedFile => [new("get_document_overview")],
                NotebookIntent.Mixed => [new("get_document_overview"), new("query_tables"), new("search_documents")],
                _ => [new("query_tables"), new("search_documents")]
            };

        if (intent == NotebookIntent.Mixed)
        {
            // Coalesce per-file overviews without evicting a calculation or search from a full plan.
            var remaining = steps.Where(s => s.Tool != "get_document_overview").ToArray();
            if (remaining.Length < 3) return [new("get_document_overview"), .. remaining];
        }
        if (intent == NotebookIntent.NamedFile && steps.Count < 3 && !steps.Any(s => s.Tool == "get_document_overview"))
            return [new("get_document_overview"), .. steps];
        return steps;
    }

    private static async Task<RetrievalScope?> ResolveToolScopeAsync(
        AgentStep step, RetrievalScope scope, IAgentDocumentStore catalog,
        Dictionary<Guid, string> expected, CancellationToken ct)
    {
        var filter = new EvidenceFilter(step.FileName, step.Page, step.Year, step.Quarter, step.Category, step.Tags);
        var target = filter is (null, null, null, null, null, null) ? scope : scope with { Filter = filter };
        var sources = await catalog.SourcesAsync(target, ct);
        if (sources.Count == 0 && target.Filter is not null)
        {
            if (step.Tool == "query_tables") return null;
            target = scope;
            sources = await catalog.SourcesAsync(scope, ct);
        }
        if (step.Tool != "query_tables")
        {
            foreach (var source in sources) expected[source.Id] = source.FileName;
        }
        return target;
    }

    private static RetrievalMetrics CompleteMetrics(RetrievalMetrics metrics, long elapsedMs, int count,
        bool tableCalculationUsed, bool usedOverview, bool usedSearch)
        => metrics with
        {
            RetrievalMs = elapsedMs,
            CandidateCount = count,
            Abstained = metrics.Abstained && count == 0,
            TableCalculationUsed = tableCalculationUsed,
            ContextStrategy = (tableCalculationUsed, usedOverview, usedSearch) switch
            {
                (true, false, false) => "ExactTableOnly",
                _ when metrics.FullContextUsed => "FullContext",
                (_, true, false) => "Overview",
                _ => "AgentRetrieval"
            }
        };

    private static void RecordCoverage(Activity? activity, RetrievalMetrics metrics, int covered, int missing)
    {
        activity?.SetTag("retrieval.covered", covered);
        activity?.SetTag("retrieval.missing", missing);
        activity?.SetTag("retrieval.table_calculation", metrics.TableCalculationUsed);
        activity?.SetTag("retrieval.context_strategy", metrics.ContextStrategy);
    }

    private async Task<IReadOnlyList<RetrievalResult>> ExpandFusedTablesAsync(
        IReadOnlyList<RetrievalResult> fused, IReadOnlyList<RetrievalResult> prior,
        RetrievalScope scope, int topK, int fullBudget, CancellationToken ct)
    {
        if (treeStore is null) return fused;
        var anchors = fused.Where(h => h.NodeId.HasValue && DocumentTreeContext.IsTableHit(h)).ToArray();
        if (anchors.Length == 0) return fused;

        // FullContext disabled still permits ordinary tree expansion. Count previous tools and all
        // reserved branch hits first so a missing row can never displace a direct match.
        var remaining = fullBudget > 0 ? fullBudget : DocumentTreeContext.DefaultTokenBudget;
        var seen = new HashSet<Guid>();
        foreach (var hit in prior.Concat(fused))
        {
            if (seen.Add(hit.ChunkId)) remaining -= EvidenceCost(hit);
        }
        var tables = anchors.ToLookup(h => (h.DocumentId, h.NodeId));
        var selected = fused.ToList();
        if (remaining > 0)
        {
            var expanded = await treeStore.ExpandContextAsync(anchors, scope, Math.Clamp(topK * 4, 24, 48), ct);
            var missing = expanded.Where(h => tables.Contains((h.DocumentId, h.NodeId)) && seen.Add(h.ChunkId))
                .OrderBy(h => tables[(h.DocumentId, h.NodeId)].Min(a => Math.Abs(a.ChunkIndex - h.ChunkIndex)));
            foreach (var row in missing)
            {
                var cost = EvidenceCost(row);
                if (cost > remaining) continue;
                selected.Add(row);
                remaining -= cost;
            }
        }

        return selected.GroupBy(h => (h.DocumentId, h.NodeId, Chunk: tables.Contains((h.DocumentId, h.NodeId)) ? null : (Guid?)h.ChunkId))
            .SelectMany(group => group.OrderBy(h => h.ChunkIndex)).ToArray();

        static int EvidenceCost(RetrievalResult hit)
            => EmbeddingBatchExecutor.EstimateTokens(hit.Content)
                + (hit.ContextExcerpt is { } excerpt ? EmbeddingBatchExecutor.EstimateTokens(excerpt) : 0);
    }

    private enum OverviewMode { Inventory, Planned, CutoffRecovery }

    private async Task<(IReadOnlyList<RetrievalResult> Hits, RetrievalMetrics Metrics)> ReadOverviewAsync(
        string query, RetrievalScope target, IAgentDocumentStore catalog, OverviewMode mode, CancellationToken ct)
    {
        using var activity = DocMindTelemetry.ActivitySource.StartActivity("retrieval.overview");
        var summaries = await catalog.OverviewAsync(target, ct);
        if (mode == OverviewMode.Inventory || !reranker.IsEnabled || summaries.Count == 0) return (summaries, new(0, 0, summaries.Count, ""));
        var inputs = summaries.Select(h => h with { Content = h.ContextExcerpt ?? h.Content }).ToArray();
        var ranked = await reranker.RerankAsync(query, inputs, inputs.Length, ct);
        var originals = summaries.ToDictionary(h => h.ChunkId);
        var hits = ranked.Results.Select(r => originals[r.ChunkId] with
        {
            RerankScore = ranked.Scores?.TryGetValue(r.ChunkId, out var score) == true ? score : null
        }).ToList();

        if (mode == OverviewMode.Planned && hits.Count < summaries.Count)
        {
            // Whole-notebook overview queries ("what files are uploaded / summarize each file") must never be
            // abstained away by a strict lexical/passage MinScore cutoff.
            var seen = hits.Select(h => h.ChunkId).ToHashSet();
            foreach (var summary in summaries)
            {
                if (seen.Add(summary.ChunkId))
                {
                    var score = ranked.Scores?.TryGetValue(summary.ChunkId, out var s) == true ? s : (double?)null;
                    hits.Add(summary with { RerankScore = score });
                }
            }
        }

        var abstained = mode == OverviewMode.CutoffRecovery && ranked.CutoffApplied && hits.Count == 0;
        return (hits, new(0, 0, hits.Count, "", ranked.RerankMs, ranked.Reranked, ranked.FallbackUsed,
            Abstained: abstained, TopRerankScore: ranked.TopScore,
            FilteredByCutoffCount: mode == OverviewMode.Planned ? 0 : ranked.FilteredCount));
    }

    internal static bool IsNotebookOverviewQuery(string query)
        => NotebookOverviewPolicy.IsNotebookOverviewQuery(query);

    internal static bool QueryMentionsSpecificFile(string query, IReadOnlyList<ScopedSource> sources)
        => NotebookOverviewPolicy.QueryMentionsSpecificFile(query, sources);

    internal static string[] ExtractDistinctIdentifierQueries(string query)
        => NotebookOverviewPolicy.ExtractDistinctIdentifierQueries(query);

    private static IReadOnlyList<RetrievalResult> FuseMultiBranchHits(
        IReadOnlyList<IReadOnlyList<RetrievalResult>> branches, int topK)
    {
        // Order each branch with direct retrieval hits ahead of passive tree-expanded neighbors so
        // earlier-page neighbor chunks never steal RRF rank or branch-reservation slots from an actual hit.
        var orderedBranches = branches.Select(b => b
            .OrderByDescending(h => h.VectorRanked || h.LexicalRanked || h.RrfScore > 0 || h.RerankScore.HasValue)
            .ThenByDescending(h => h.RerankScore ?? h.RrfScore)
            .ToArray()).ToArray();

        var fused = orderedBranches.SelectMany(b => b.Select((hit, i) => (hit, score: 1d / (61 + i))))
            .GroupBy(t => t.hit.ChunkId).Select(g => g.First().hit with
            {
                RrfScore = g.Sum(x => x.score),
                VectorRanked = g.Any(x => x.hit.VectorRanked),
                LexicalRanked = g.Any(x => x.hit.LexicalRanked),
                VectorScore = g.Max(x => x.hit.VectorScore),
                LexicalScore = g.Max(x => x.hit.LexicalScore),
                RerankScore = g.Max(x => x.hit.RerankScore)
            })
            .OrderByDescending(h => h.RrfScore).ToArray();
        var byChunk = fused.ToDictionary(h => h.ChunkId);

        // Reserve at least 1-2 top hits per sub-query branch so one multi-chunk SKU cannot crowd out another SKU.
        var targetCount = Math.Max(topK, Math.Min(orderedBranches.Length * 2, 15));
        var selected = new List<RetrievalResult>(targetCount);
        var seen = new HashSet<Guid>();
        var reservedPerBranch = orderedBranches.Length <= 3 ? 2 : 1;
        foreach (var branch in orderedBranches)
        {
            var added = 0;
            foreach (var hit in branch)
            {
                if (added >= reservedPerBranch || selected.Count >= targetCount) break;
                if (seen.Add(hit.ChunkId))
                {
                    selected.Add(byChunk[hit.ChunkId]);
                    added++;
                }
            }
        }
        foreach (var hit in ReciprocalRankFusion.DiverseTop(fused, targetCount))
        {
            if (selected.Count >= targetCount) break;
            if (seen.Add(hit.ChunkId))
                selected.Add(hit);
        }
        return selected;
    }

    private static RetrievalMetrics MergeMetrics(RetrievalMetrics a, RetrievalMetrics b) => a with
    {
        EmbeddingMs = a.EmbeddingMs + b.EmbeddingMs, RerankMs = a.RerankMs + b.RerankMs,
        Reranked = a.Reranked || b.Reranked, RerankFallback = a.RerankFallback || b.RerankFallback,
        Abstained = a.Abstained || b.Abstained,
        TopRerankScore = a.TopRerankScore is double x && b.TopRerankScore is double y ? Math.Max(x, y) : a.TopRerankScore ?? b.TopRerankScore,
        FilteredByCutoffCount = a.FilteredByCutoffCount + b.FilteredByCutoffCount
    };
}
