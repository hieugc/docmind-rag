using System.Diagnostics;
using System.Text.RegularExpressions;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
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
        IReadOnlyList<string> Missing,
        bool SummaryOnly,
        EvidenceAssessment? EvidenceAssessment = null);

    internal async Task<FullPipelineEvalOutcome> EvaluateFullPipelineAsync(
        string query, RetrievalScope scope, int topK, RetrievalTrace trace, CancellationToken ct,
        IReadOnlyList<KnowledgeDocument>? scopedDocs = null)
    {
        var (fullBudget, _) = ragPolicy is null
            ? (0, (int?)null)
            : await ragPolicy.ResolveRuntimeBudgetAsync(ct);
        var docs = scopedDocs ?? await ListScopedDocumentsSafeAsync(scope, ct);
        var collected = await CollectAsync(query, scope, topK, fullBudget, ct, trace, scopedDocs: docs);
        var truncated = TruncatedSources(docs, scope, collected.Hits);
        var assessment = EvidenceCompletenessVerifier.Assess(
            query, collected.Hits, docs, truncated, collected.TableCalculation ?? collected.Exact?.Text);
        var tier = collected.Exact is not null
            ? "ExactTable"
            : collected.Metrics.FullContextUsed
                ? "FullContext"
                : "AgentRetrieval";
        return new FullPipelineEvalOutcome(
            collected.Hits, collected.Metrics, tier, collected.Exact, collected.TableCalculation,
            collected.Missing, collected.SummaryOnly, assessment);
    }

    private sealed record Collected(IReadOnlyList<RetrievalResult> Hits, RetrievalMetrics Metrics,
        StructuredTableAnswer? Exact, IReadOnlyList<string> Missing, string? TableCalculation,
        bool SummaryOnly = false, string? CorpusOverview = null, string? EffectiveQuery = null);

    private async Task<Collected> CollectAsync(string query, RetrievalScope scope, int topK, int fullBudget, CancellationToken ct,
        RetrievalTrace? trace = null,
        RetrievalMode? retrievalMode = null,
        IReadOnlyList<KnowledgeDocument>? scopedDocs = null,
        IReadOnlyList<ChatTurn>? history = null,
        IQueryRewriter? fallbackRewriter = null)
    {
        using var activity = DocMindTelemetry.ActivitySource.StartActivity("retrieval.agent");
        var watch = Stopwatch.StartNew();
        var effectiveMode = retrievalMode ?? ragPolicy?.DefaultRetrievalMode ?? RetrievalMode.Fast;
        var maxRounds = Math.Clamp(ragPolicy?.MaxRetrievalRounds ?? 2, 1, 2);
        var maxToolCalls = Math.Clamp(ragPolicy?.MaxToolCallsPerRequest ?? 4, 1, 12);
        var maxBudgetMs = Math.Clamp(ragPolicy?.MaxRetrievalBudgetMs ?? 20_000, 1000, 120_000);
        var maxEvidenceTokens = Math.Clamp(ragPolicy?.MaxSupplementaryEvidenceTokens ?? 16_000, 1000, 100_000);
        var roundsExecuted = 1;
        var toolCallsExecuted = 0;
        var round2Used = false;
        string? supplementaryStopReason = null;

        var catalog = store as IAgentDocumentStore;
        var intent = NotebookIntent.Ordinary;
        if (catalog is not null && IsNotebookOverviewQuery(query))
        {
            // Check names outside the planner's 20-file window before taking the inventory shortcut.
            intent = NotebookOverviewPolicy.ClassifyOverview(query, await catalog.SourcesAsync(scope, ct));
            if (intent == NotebookIntent.Inventory)
            {
                var overview = await ReadOverviewAsync(query, scope, catalog, OverviewMode.Inventory, ct);
                var inventory = overview.Metrics with
                {
                    RetrievalMs = watch.ElapsedMilliseconds,
                    ContextStrategy = "Overview",
                    RetrievalMode = effectiveMode.ToString(),
                    RetrievalRounds = 1,
                    ToolCallsExecuted = 1,
                    SupplementaryStopReason = "sufficient"
                };
                RecordCoverage(activity, inventory, overview.Hits.Count, 0);
                trace?.Record("get_document_overview", PromptEvidence(overview.Hits, true));
                return new(overview.Hits, inventory, null, [], null, SummaryOnly: true, EffectiveQuery: query);
            }
        }

        var plannerEnabled = agentPlanner is not null && await agentPlanner.IsEnabledAsync(ct);
        var plannerSources = catalog is null ? [] : await catalog.PlannerSourcesAsync(scope, ct);
        long? plannerMs = null;
        long? fallbackRewriteMs = null;
        AgentPlan planned;
        if (!plannerEnabled)
        {
            planned = new AgentPlan([]);
        }
        else
        {
            var plannerSw = Stopwatch.StartNew();
            planned = await agentPlanner!.PlanAsync(query, plannerSources, history, ct);
            plannerSw.Stop();
            plannerMs = plannerSw.ElapsedMilliseconds;
        }

        // 1-call Unified Planner: adopt standaloneQuery from AgentPlanner when available; otherwise fall back
        // to the dedicated QueryRewriter only when history is present and planner omitted standaloneQuery.
        if (!string.IsNullOrWhiteSpace(planned.StandaloneQuery))
        {
            query = planned.StandaloneQuery;
            fallbackRewriteMs = 0;
        }
        else if (history is { Count: > 0 } && fallbackRewriter is not null)
        {
            var rewriteSw = Stopwatch.StartNew();
            query = await fallbackRewriter.RewriteAsync(query, history, ct);
            rewriteSw.Stop();
            fallbackRewriteMs = rewriteSw.ElapsedMilliseconds;
            DocMindTelemetry.StepDurationMs.Record(fallbackRewriteMs.Value, new KeyValuePair<string, object?>("step", "rewrite"));
        }

        long? tableQueryMs = null;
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
        string? corpusOverview = null;

        // When the scope has spreadsheets/tables and the planner omitted query_tables (on non-overview
        // queries), auto-probe table calculation ONLY if the planner did not explicitly set needsTableQuery=false
        // (preserving L1 safety for legacy plans where NeedsTableQuery is null while cutting wasted 1-2.5s calls).
        if (!automatic && intent == NotebookIntent.Ordinary && tableQuery is not null
            && planned.NeedsTableQuery != false
            && !plan.Any(s => s.Tool == "query_tables")
            && plannerSources.Any(s => s.HasTables)
            && toolCallsExecuted < maxToolCalls
            && (maxToolCalls > 1 || plan.Count == 0))
        {
            using var autoTable = DocMindTelemetry.ActivitySource.StartActivity("retrieval.query_tables.auto");
            toolCallsExecuted++;
            var autoTableSw = Stopwatch.StartNew();
            var autoExact = await tableQuery.TryAnswerAsync(query, scope, ct);
            autoTableSw.Stop();
            tableQueryMs = (tableQueryMs ?? 0) + autoTableSw.ElapsedMilliseconds;
            if (autoExact is not null)
            {
                exact = autoExact;
                hits.AddRange(autoExact.Evidence);
                trace?.Record("query_tables", autoExact.Evidence);
            }
        }

        // Keep table citations first, because the deterministic calculator has already numbered them.
        foreach (var step in plan.OrderByDescending(s => s.Tool == "query_tables").Take(3))
        {
            ct.ThrowIfCancellationRequested();
            if (toolCallsExecuted >= maxToolCalls) break;
            using var tool = DocMindTelemetry.ActivitySource.StartActivity("retrieval." + step.Tool);
            var target = catalog is null ? scope : await ResolveToolScopeAsync(query, step, scope, catalog, expected, ct);
            if (target is null) continue;

            if (step.Tool == "query_tables")
            {
                if (tableQuery is null || exact is not null) continue;
                toolCallsExecuted++;
                var tableInput = step.Query ?? query;
                if (step.Query is not null && !string.Equals(step.Query, query, StringComparison.Ordinal)
                    && QuoteCurrencyConversion.ParseInstruction(step.Query) is not null)
                    tableInput = query;
                var tableSw = Stopwatch.StartNew();
                exact = await tableQuery.TryAnswerAsync(tableInput, target, ct);
                tableSw.Stop();
                tableQueryMs = (tableQueryMs ?? 0) + tableSw.ElapsedMilliseconds;
                if (exact is null) continue;
                hits.AddRange(exact.Evidence);
                trace?.Record(step.Tool, exact.Evidence);
                if (automatic && intent == NotebookIntent.Ordinary) break;
            }
            else if (step.Tool == "get_document_overview" && catalog is not null)
            {
                toolCallsExecuted++;
                var overview = await ReadOverviewAsync(query, target, catalog, OverviewMode.Planned, ct);
                metrics = MergeMetrics(metrics, overview.Metrics);
                searched = true;
                usedOverview = true;
                hits = MergeSummaries(hits, overview.Hits).ToList();
                trace?.Record(step.Tool, overview.Hits);
            }
            else
            {
                toolCallsExecuted++;
                usedSearch = true;
                await SearchAsync(step, target);
                if (automatic && !metrics.FullContextUsed && !metrics.Abstained && !reranker.IsEnabled &&
                    catalog is not null && treeStore is not null && target.NodeIds is not { Count: > 0 })
                {
                    var summaries = await catalog.OverviewAsync(target, ct);
                    var matched = hits.Select(h => h.DocumentId).ToHashSet();
                    var selected = summaries.Where(h => h.ContextExcerpt is not null
                        && (matched.Count == 0 || matched.Contains(h.DocumentId))).ToArray();
                    hits = MergeSummaries(hits, selected).ToList();
                    if (selected.Length > 0) trace?.Record("get_document_overview", selected);
                }
            }
        }
        if (!searched && exact is null)
        {
            if (toolCallsExecuted < maxToolCalls)
            {
                toolCallsExecuted++;
                usedSearch = true;
                await SearchAsync(new("search_documents"), scope);
            }
            else
            {
                supplementaryStopReason = "budget_exhausted";
            }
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
            ct.ThrowIfCancellationRequested();
            if (maxRounds < 2 || toolCallsExecuted >= maxToolCalls || watch.ElapsedMilliseconds >= maxBudgetMs)
            {
                supplementaryStopReason ??= "budget_exhausted";
            }
            else
            {
                using var repair = DocMindTelemetry.ActivitySource.StartActivity("retrieval.crag");
                var names = repairCoverage ? missing.Select(id => expected[id]).ToArray() : [];
                var retry = await agentPlanner!.RewriteAsync(query, names, ct);
                ct.ThrowIfCancellationRequested();
                if (retry is not null)
                {
                    // Rebuild from the caller's scope, never the last planner step's filter.
                    var narrowed = repairCoverage ? scope with { DocumentIds = missing, DocumentId = null } : scope;
                    var recovered = await RetrieveAsync(retry, narrowed, repairCoverage ? Math.Min(missing.Length, 15) : topK, ct);
                    var accepted = repairCoverage ? recovered.Hits.Where(h => missing.Contains(h.DocumentId)).ToArray() : recovered.Hits;
                    trace?.Recover(hits, accepted, "crag");
                    AddUnique(accepted);
                    metrics = MergeMetrics(metrics, recovered.Metrics);
                    missing = missing.Except(hits.Select(h => h.DocumentId)).ToArray();
                    round2Used = true;
                    roundsExecuted = 2;
                    toolCallsExecuted++;
                }
            }
        }

        // V4 N3: Bounded Round-2 supplementary retrieval in Auto mode (shares Round-2 budget with CRAG; never opens Round 3).
        if (effectiveMode == RetrievalMode.Auto && exact is null && !metrics.FullContextUsed)
        {
            ct.ThrowIfCancellationRequested();
            var docsForCheck = scopedDocs ?? await ListScopedDocumentsSafeAsync(scope, ct);
            var truncForCheck = TruncatedSources(docsForCheck, scope, hits);
            var round1Assessment = EvidenceCompletenessVerifier.Assess(query, hits, docsForCheck, truncForCheck, tableCalculation);
            var unresolvedRefs = ExtractUnresolvedCrossReferences(query, hits);
            var hasFactGaps = round1Assessment is { MissingFacts.Count: > 0 } || unresolvedRefs.Count > 0;

            if (round2Used)
            {
                supplementaryStopReason = "crag_used_round2";
            }
            else if (maxRounds < 2)
            {
                supplementaryStopReason = "budget_exhausted";
            }
            else if (!hasFactGaps)
            {
                supplementaryStopReason = round1Assessment is { HasUnindexedGap: true }
                    ? "outside_indexed_pages"
                    : "sufficient";
            }
            else if (toolCallsExecuted >= maxToolCalls
                || watch.ElapsedMilliseconds >= maxBudgetMs
                || hits.Sum(h => EstimateTokens(h.Content)) >= maxEvidenceTokens)
            {
                supplementaryStopReason = "budget_exhausted";
            }
            else
            {
                using var suppActivity = DocMindTelemetry.ActivitySource.StartActivity("retrieval.supplementary");
                var gapHints = unresolvedRefs.Concat(round1Assessment?.MissingFacts ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var suppQuery = plannerEnabled
                    ? await agentPlanner!.RewriteAsync(query, gapHints, ct)
                    : null;
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(suppQuery))
                    suppQuery = BuildDeterministicSupplementaryQuery(query, gapHints);

                if (!string.IsNullOrWhiteSpace(suppQuery))
                {
                    var beforeIds = hits.Select(h => h.ChunkId).ToHashSet();
                    var beforeSnapshot = hits.ToArray();
                    // Fetch enough candidates to look past already-retrieved chunks mentioning the cross-reference.
                    var suppTopK = Math.Clamp(topK + beforeIds.Count, topK, 10);
                    var recovered = await RetrieveAsync(suppQuery, scope, suppTopK, ct);
                    round2Used = true;
                    roundsExecuted = 2;
                    toolCallsExecuted++;
                    var newHits = recovered.Hits.Where(h => !beforeIds.Contains(h.ChunkId)).Take(topK).ToArray();
                    metrics = MergeMetrics(metrics, recovered.Metrics);
                    // Record every executed Round-2 Auto attempt in evaluation trace, including empty no_new_evidence runs.
                    trace?.Recover(beforeSnapshot, newHits, "supplementary_retrieval");
                    if (newHits.Length > 0)
                    {
                        AddUnique(newHits);
                        supplementaryStopReason = "recovered";
                    }
                    else
                    {
                        supplementaryStopReason = "no_new_evidence";
                    }
                }
                else
                {
                    supplementaryStopReason = "sufficient";
                }
            }
        }
        else if (effectiveMode == RetrievalMode.Fast)
        {
            supplementaryStopReason ??= round2Used ? "crag_used_round2" : "fast_mode";
        }
        else
        {
            supplementaryStopReason ??= "sufficient";
        }

        metrics = CompleteMetrics(metrics, watch.ElapsedMilliseconds, hits.Count,
            exact is not null || tableCalculation is not null, usedOverview, usedSearch) with
        {
            RetrievalMode = effectiveMode.ToString(),
            RetrievalRounds = roundsExecuted,
            ToolCallsExecuted = toolCallsExecuted,
            SupplementaryStopReason = supplementaryStopReason,
            PlannerMs = plannerMs,
            RewriteMs = fallbackRewriteMs ?? metrics.RewriteMs,
            TableQueryMs = tableQueryMs
        };
        RecordCoverage(activity, metrics, hits.Select(h => h.DocumentId).Distinct().Count(), missing.Length);
        return new(hits, metrics, exact, missing.Select(id => expected[id]).ToArray(), tableCalculation,
            CorpusOverview: corpusOverview, EffectiveQuery: query);

        async Task SearchAsync(AgentStep step, RetrievalScope target)
        {
            searched = true;
            var exceededFullContext = false;
            if (fullBudget > 0)
            {
                if (await store.TryGetScopedFullContextAsync(target, fullBudget, ct) is { } full)
                {
                    trace?.Record("full_context", full);
                    AddUnique(full);
                    metrics = metrics with { FullContextUsed = true };
                    return;
                }
                exceededFullContext = true;
                if (corpusOverview is null && catalog is not null)
                    corpusOverview = await BuildBoundedCorpusOverviewAsync(catalog, target, ct);
            }
            var queries = step.Queries is { Length: > 0 } ? step.Queries.Distinct().ToArray() : [step.Query ?? query];
            if (queries.Length == 1)
            {
                var splitCodes = ExtractDistinctIdentifierQueries(queries[0]);
                if (splitCodes.Length >= 2)
                    queries = splitCodes;
            }
            // Scale topK above real FullContext budgets for single-query search; keep caller topK for multi-branch queries.
            var searchTopK = exceededFullContext && queries.Length == 1 && fullBudget >= 100
                ? Math.Min(topK * 2, 12)
                : topK;
            if (queries.Length == 1)
            {
                var found = await RetrieveAsync(queries[0], target, searchTopK, ct);
                trace?.Record(step.Tool, found.Hits, found.Ranked);
                AddUnique(found.Hits);
                metrics = MergeMetrics(metrics, found.Metrics);
                return;
            }

            var branches = new List<RetrievalBranch>(queries.Length);
            if (parallel is not null)
                branches.AddRange(await Task.WhenAll(queries.Select(q => parallel.SearchAsync(q, target, searchTopK, ct))));
            else
                foreach (var q in queries)
                    branches.Add(await RetrieveAsync(q, target, searchTopK, ct));

            foreach (var branch in branches)
                metrics = MergeMetrics(metrics, branch.Metrics);
            var fused = MultiBranchFusion.Fuse(branches.Select(b => b.Hits).ToArray(), searchTopK);
            var expanded = await ExpandFusedTablesAsync(fused, hits, target, searchTopK, fullBudget, ct);
            // Fuse direct ranks separately. The evidence list can contain reordered table rows and summaries.
            trace?.Record(step.Tool, expanded, MultiBranchFusion.Fuse(branches.Select(b => b.Ranked).ToArray(), searchTopK));
            AddUnique(expanded);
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
        string query, AgentStep step, RetrievalScope scope, IAgentDocumentStore catalog,
        Dictionary<Guid, string> expected, CancellationToken ct)
    {
        // Poka-Yoke Convention 3 (docs/RAG-CONVENTIONS.md): planner-inferred fileName is a SOFT boost
        // in search_documents, never a hard SQL exclusion, unless the user explicitly named that file.
        var explicitFileMention = !string.IsNullOrWhiteSpace(step.FileName)
            && QueryMentionsFileName(query, step.FileName);
        var hardFileName = step.Tool == "query_tables" || explicitFileMention ? step.FileName : null;

        IReadOnlyDictionary<Guid, double>? softBoosts = scope.SoftDocumentBoosts;
        if (!string.IsNullOrWhiteSpace(step.FileName) && hardFileName is null)
        {
            var hinted = await catalog.SourcesAsync(
                scope with { Filter = new EvidenceFilter(step.FileName, null, null, null, null, null) }, ct);
            if (hinted.Count > 0)
            {
                var merged = scope.SoftDocumentBoosts is null
                    ? new Dictionary<Guid, double>(hinted.Count)
                    : new Dictionary<Guid, double>(scope.SoftDocumentBoosts);
                foreach (var source in hinted)
                    merged[source.Id] = Math.Max(merged.GetValueOrDefault(source.Id), 0.008);
                softBoosts = merged;
            }
        }

        var filter = new EvidenceFilter(hardFileName, step.Page, step.Year, step.Quarter, step.Category, step.Tags);
        var target = filter is (null, null, null, null, null, null)
            ? scope with { SoftDocumentBoosts = softBoosts }
            : scope with { Filter = filter, SoftDocumentBoosts = softBoosts };

        var sources = await catalog.SourcesAsync(target, ct);
        if (sources.Count == 0 && target.Filter is not null)
        {
            if (step.Tool == "query_tables") return null;
            target = scope with { SoftDocumentBoosts = softBoosts };
            sources = await catalog.SourcesAsync(target, ct);
        }

        if (step.Tool != "query_tables")
        {
            foreach (var source in sources) expected[source.Id] = source.FileName;
        }
        return target;
    }

    private static async Task<string?> BuildBoundedCorpusOverviewAsync(
        IAgentDocumentStore catalog, RetrievalScope target, CancellationToken ct)
    {
        const int maxOverviewTokens = 2_000;
        var summaries = await catalog.OverviewAsync(target, ct);
        if (summaries.Count == 0) return null;

        var lines = new List<string>(summaries.Count);
        var usedTokens = 0;
        foreach (var item in summaries.OrderBy(s => s.DocumentId))
        {
            var excerpt = string.IsNullOrWhiteSpace(item.ContextExcerpt) ? item.Content : item.ContextExcerpt;
            if (string.IsNullOrWhiteSpace(excerpt)) continue;
            var compact = excerpt.Length > 280 ? excerpt[..280].TrimEnd() + "..." : excerpt.Trim();
            var line = $"- {item.FileName}: {compact.Replace('\n', ' ')}";
            var est = EstimateTokens(line);
            if (usedTokens + est > maxOverviewTokens) break;
            lines.Add(line);
            usedTokens += est;
        }
        return lines.Count > 0 ? string.Join('\n', lines) : null;
    }

    private static bool QueryMentionsFileName(string query, string fileName)
    {
        if (query.Contains(fileName, StringComparison.OrdinalIgnoreCase))
            return true;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        return stem.Length >= 4 && query.Contains(stem, StringComparison.OrdinalIgnoreCase);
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

        var budget = MultiBranchFusion.ReserveEvidence(prior, fused, fullBudget);
        var expanded = budget.RemainingTokens > 0
            ? await treeStore.ExpandContextAsync(anchors, scope, Math.Clamp(topK * 4, 24, 48), ct)
            : [];
        return MultiBranchFusion.MergeRows(fused, anchors, expanded, budget);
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

    private static IReadOnlyList<string> ExtractUnresolvedCrossReferences(string query, IReadOnlyList<RetrievalResult> hits)
    {
        var retrievedFileNames = hits.Select(h => h.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var queryCodes = EvidenceCompletenessVerifier.ExtractExplicitQueryCodes(query)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = new List<string>();
        foreach (var hit in hits)
        {
            foreach (Match m in FormalCrossReferenceCodeRegex().Matches(hit.Content))
            {
                var code = m.Value.Trim();
                if (code.Length < 4 || queryCodes.Contains(code)) continue;
                var normalizedCode = code.Replace('-', '_');
                var alreadyLoaded = retrievedFileNames.Any(f =>
                    f.Contains(code, StringComparison.OrdinalIgnoreCase)
                    || f.Contains(normalizedCode, StringComparison.OrdinalIgnoreCase));
                if (!alreadyLoaded && !found.Contains(code, StringComparer.OrdinalIgnoreCase))
                    found.Add(code);
            }
        }
        return found;
    }

    private static string BuildDeterministicSupplementaryQuery(string originalQuery, string[] gapHints)
        => gapHints.Length == 0 ? originalQuery : $"{string.Join(' ', gapHints.Take(4))} {originalQuery}".Trim();

    // Pure Tier-4 formal document/reference code pattern (e.g., PL-2027-09, DOC-42, ISO-27001); no EN/VI keywords.
    [GeneratedRegex(@"\b(?!(?:19|20)\d{2}-\d{2}-\d{2}\b)[A-Z]{2,8}[-_]\d{2,6}(?:[-_][A-Z0-9]{1,8})?\b", RegexOptions.CultureInvariant)]
    private static partial Regex FormalCrossReferenceCodeRegex();

    private static RetrievalMetrics MergeMetrics(RetrievalMetrics a, RetrievalMetrics b) => a with
    {
        EmbeddingMs = a.EmbeddingMs + b.EmbeddingMs, RerankMs = a.RerankMs + b.RerankMs,
        Reranked = a.Reranked || b.Reranked, RerankFallback = a.RerankFallback || b.RerankFallback,
        Abstained = a.Abstained || b.Abstained,
        TopRerankScore = a.TopRerankScore is double x && b.TopRerankScore is double y ? Math.Max(x, y) : a.TopRerankScore ?? b.TopRerankScore,
        FilteredByCutoffCount = a.FilteredByCutoffCount + b.FilteredByCutoffCount
    };
}
