using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;

namespace DocMind.IntegrationTests;

public sealed partial class V3Wave1And2ATests
{
    private sealed class TableBranches(RetrievalResult sixth, RetrievalResult seventh) : IParallelRetrieval
    {
        public int Calls { get; private set; }

        public Task<(IReadOnlyList<RetrievalResult> Hits, RetrievalMetrics Metrics)> SearchAsync(
            string query, RetrievalScope scope, int topK, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(5, topK);
            IReadOnlyList<RetrievalResult> hits = [query == "second" ? sixth : seventh];
            return Task.FromResult((hits, new RetrievalMetrics(1, 0, 1, "Mock")));
        }
    }

    [PostgresFact]
    public async Task FusionRestoresMissingRowsOfNewTable()
        => await VerifyTableFusionAsync(DocumentNodeType.Table);

    [PostgresFact]
    public async Task FusionRestoresMissingRowsOfLegacyFigure()
        => await VerifyTableFusionAsync(DocumentNodeType.Figure);

    [PostgresFact]
    public async Task PlannerAndExpansionRecognizeLegacyTableBeyondOrdinaryRadius()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        var doc = Document(notebook, "legacy.pdf");
        var tree = new DocumentTreeBuilder(doc);
        var meta = new DocumentSourceMeta(Page: 1, FigureIndex: 1, RegionType: "TABLE");
        var table = tree.Add(new("Table", 1, "Form", SourceMeta: meta), 0);
        doc.Nodes.AddRange(tree.Build().Select(n => n.Id == table ? n with { NodeType = DocumentNodeType.Figure } : n));
        for (var i = 0; i < 12; i++)
            doc.Chunks.Add(new DocumentChunk
            {
                DocumentId = doc.Id, NodeId = table, ChunkIndex = i, Content = $"row {i}", PageNumber = 1,
                SourceMetaJson = DocumentSourceMeta.Serialize(meta)
            });
        await f.Store.SaveAsync(doc);
        var scope = new RetrievalScope(notebook.Id, doc.Id, null, [table]);
        var hit = DocumentTreeContext.AsEvidence(doc, doc.Chunks[11]);
        Assert.True(Assert.Single(await f.Store.PlannerSourcesAsync(scope, default)).HasTables);
        var rows = await f.Store.ExpandContextAsync([hit], scope, 24);
        Assert.Equal(Enumerable.Range(0, 12), rows.Select(h => h.ChunkIndex));
    }

    private static async Task VerifyTableFusionAsync(DocumentNodeType type)
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        var doc = Document(notebook, "SS4.pdf");
        var tree = new DocumentTreeBuilder(doc);
        var meta = new DocumentSourceMeta(Page: 1, FigureIndex: 9, RegionType: "table");
        var table = tree.Add(new("row", 1, "9a", IsOcr: true, SourceMeta: meta), 5);
        var prose = tree.Add(new("unrelated", 1, "Body"), 4);
        doc.Nodes.AddRange(tree.Build().Select(n => n.Id == table ? n with { NodeType = type } : n));
        foreach (var i in Enumerable.Range(4, 5))
        {
            var row = i is >= 5 and <= 7;
            doc.Chunks.Add(new DocumentChunk
            {
                DocumentId = doc.Id, ChunkIndex = i, NodeId = row ? table : prose, PageNumber = 1,
                Content = row ? $"row {i}" : "unrelated", IsOcr = true, TokenEstimate = 3,
                SourceMetaJson = row ? DocumentSourceMeta.Serialize(meta) : null
            });
        }
        doc.ChunkCount = doc.Chunks.Count;
        await f.Store.SaveAsync(doc);

        RetrievalResult Hit(int i) => DocumentTreeContext.AsEvidence(doc, doc.Chunks.Single(c => c.ChunkIndex == i), 1);
        var branches = new TableBranches(Hit(6), Hit(7));
        using var client = new ScriptedChat("""{"steps":[{"tool":"search_documents","queries":["first","second","third"]}]}""");
        var request = new ChatRequest("Đọc mục 9a", NotebookId: notebook.Id, TopK: 5);
        var result = await AskAsync(f.Chat(client, 0, parallel: branches), request);
        Assert.Equal(3, branches.Calls);
        Assert.Equal([Hit(5).ChunkId, Hit(6).ChunkId, Hit(7).ChunkId], result.Citations.Select(c => c.ChunkId));
        Assert.Equal(3, result.Metrics.CandidateCount);
        Assert.DoesNotContain("unrelated", client.References);
        Assert.True(result.Citations[1].Score > 0);
        Assert.True(result.Citations[2].Score > 0);

        var scope = new RetrievalScope(notebook.Id, doc.Id, null, null);
        Assert.True(Assert.Single(await f.Store.PlannerSourcesAsync(scope, default)).HasTables);
        Assert.False(Assert.Single(await f.Store.PlannerSourcesAsync(scope with { NodeIds = [prose] }, default)).HasTables);
        var neighbors = await f.Store.ExpandContextAsync([Hit(7)], scope, 24);
        Assert.Equal([5, 6, 7], neighbors.Select(h => h.ChunkIndex));

        var limited = await AskAsync(f.Chat(client, 1, parallel: branches), request);
        Assert.Equal([Hit(6).ChunkId, Hit(7).ChunkId], limited.Citations.Select(c => c.ChunkId));
    }

    [PostgresFact]
    public async Task DatabaseLimitsTextToEightAndTablesToTwentyFourNeighborsPerSide()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        foreach (var (type, radius) in new[] { (DocumentNodeType.Section, 8), (DocumentNodeType.Table, 24) })
        {
            var doc = Document(notebook, $"{type}.pdf");
            var tree = new DocumentTreeBuilder(doc);
            var node = tree.Add(new("body", 1, null, TreePath: [new("group", type, "Group")]), 0);
            doc.Nodes.AddRange(tree.Build());
            for (var i = 0; i < 26; i++)
                doc.Chunks.Add(new DocumentChunk { DocumentId = doc.Id, NodeId = node, ChunkIndex = i, Content = $"line {i}" });
            doc.ChunkCount = doc.Chunks.Count;
            await f.Store.SaveAsync(doc);
            var scope = new RetrievalScope(notebook.Id, doc.Id, null, [node]);
            var anchor = DocumentTreeContext.AsEvidence(doc, doc.Chunks[0]);
            var eligible = doc.Chunks.Skip(1).Take(radius).Select(c => DocumentTreeContext.AsEvidence(doc, c)).ToArray();
            var expected = DocumentTreeContext.Expand([anchor], doc.Nodes, eligible, 32);
            var expanded = await f.Store.ExpandContextAsync([anchor], scope, 32);
            Assert.Equal(Enumerable.Range(0, radius + 1), expanded.Select(h => h.ChunkIndex));
            Assert.Equal(expected.Select(h => h.ChunkId), expanded.Select(h => h.ChunkId));
        }
    }

    private sealed class PriorTable(RetrievalResult prior) : IStructuredTableQueryService
    {
        public Task<StructuredTableAnswer?> TryAnswerAsync(string query, RetrievalScope scope, CancellationToken ct)
            => Task.FromResult<StructuredTableAnswer?>(new("Value [1]", [prior]));
    }

    private sealed class MixedBranches(RetrievalResult[] first, RetrievalResult[] second) : IParallelRetrieval
    {
        public Task<(IReadOnlyList<RetrievalResult> Hits, RetrievalMetrics Metrics)> SearchAsync(
            string query, RetrievalScope scope, int topK, CancellationToken ct)
        {
            var hits = query == "left" ? first : second;
            return Task.FromResult<(IReadOnlyList<RetrievalResult>, RetrievalMetrics)>((hits, new(1, 0, hits.Length, "Mock")));
        }
    }

    [PostgresFact]
    public async Task FusionDeduplicatesPriorEvidenceAndChargesExcerptsBeforeFillingTwoTables()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        var doc = Document(notebook, "tables.pdf");
        var tree = new DocumentTreeBuilder(doc);
        for (var i = 0; i < 6; i++)
        {
            var meta = i == 3 ? null : new DocumentSourceMeta(Page: 1, FigureIndex: i < 3 ? 1 : 2, RegionType: "table");
            var node = tree.Add(new($"r{i}", 1, null, SourceMeta: meta), i);
            doc.Chunks.Add(new DocumentChunk
            {
                DocumentId = doc.Id, NodeId = node, ChunkIndex = i,
                Content = $"r{i}", SourceMetaJson = DocumentSourceMeta.Serialize(meta)
            });
        }
        doc.Nodes.AddRange(tree.Build());
        doc.ChunkCount = doc.Chunks.Count;
        await f.Store.SaveAsync(doc);
        RetrievalResult Hit(int i) => DocumentTreeContext.AsEvidence(doc, doc.Chunks[i]);
        var prior = new PriorTable(Hit(0) with { ContextExcerpt = "abcdef" });
        var branches = new MixedBranches(
            [Hit(3), Hit(1) with { VectorRanked = true, VectorScore = 0.6 }],
            [Hit(5) with { RerankScore = 0.9 }, Hit(1) with { LexicalRanked = true, LexicalScore = 0.4 }]);
        using var client = new ScriptedChat("""
            {"steps":[{"tool":"search_documents","queries":["left","right"]},{"tool":"query_tables"}]}
            """);
        var request = new ChatRequest("Compare the rows", NotebookId: notebook.Id);
        // Four distinct two-character chunks plus the prior tool's two-token excerpt cost six tokens.
        var limited = await AskAsync(f.Chat(client, 6, parallel: branches, tables: prior), request);
        Assert.Equal([Hit(0).ChunkId, Hit(1).ChunkId, Hit(3).ChunkId, Hit(5).ChunkId], limited.Citations.Select(c => c.ChunkId));
        var expanded = await AskAsync(f.Chat(client, 8, parallel: branches, tables: prior), request);
        Assert.Equal(doc.Chunks.Select(c => c.Id), expanded.Citations.Select(c => c.ChunkId));
        var merged = expanded.Citations[1];
        Assert.Equal(1.0 / 61 + 1.0 / 62, merged.Score, 12);
        Assert.Equal(0.6, merged.VectorScore);
        Assert.Equal(0.4, merged.LexicalScore);
        Assert.Equal(0.9, expanded.Citations[5].RerankScore);
        Assert.False(expanded.Metrics.Abstained);
        Assert.False(expanded.Metrics.RerankFallback);
    }
}
