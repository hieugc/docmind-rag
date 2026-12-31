using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocMind.IntegrationTests;

public sealed partial class V3Wave1And2ATests
{
    private static async Task<(KnowledgeDocument Document, IngestionLease Lease)> ReserveAsync(
        PostgresDocumentStore store, Notebook notebook)
    {
        var doc = Document(notebook, "sales.xlsx");
        doc.IsActive = false;
        doc.Status = DocumentStatus.Processing;
        var job = new IngestionJob
        {
            TenantId = notebook.TenantId, NotebookId = notebook.Id, DocumentId = doc.Id, FileName = doc.FileName,
            ContentType = doc.ContentType, ContentHash = doc.ContentHash, StagingPath = "", Status = IngestionJobStatus.Uploading
        };
        await store.ReserveUploadAsync(doc, job, null, null);
        Assert.True(await store.PublishUploadAsync(job.Id));
        return (doc, Assert.IsType<IngestionLease>(await store.ClaimAsync(TimeSpan.FromMinutes(1), job.Id)));
    }

    [PostgresFact]
    public async Task FinalizePersistsCleanDecodedSummaryTitleAndSpreadsheet()
    {
        using var f = new Fixture();
        var (doc, lease) = await ReserveAsync(f.Store, await f.Store.EnsureDefaultNotebookAsync());
        using var client = new ScriptedChat("""{"summary":"A\u0000B","category":"Fin\u0000ance/Accounting","tags":["s\u0000ales"]}""");
        var summaries = new DocumentTreeSummaryService(client, f.Embeddings, false, f.Prompts);
        var tree = new DocumentTreeBuilder(doc);
        var source = new DocumentSourceMeta(Sheet: "Sa\0les", RowStart: 2, RowEnd: 2);
        var node = tree.Add(new("12", null, "Ro\0ws", SourceMeta: source), 0);
        doc.Chunks.Add(new DocumentChunk
        {
            DocumentId = doc.Id, NodeId = node, Content = "12",
            SourceMetaJson = tree.Build().Single(n => n.Id == node).SourceMetaJson
        });
        doc.ChunkCount = 1;
        doc.Nodes.AddRange(await summaries.SummarizeRootOnlyAsync(tree.Build(), doc.Chunks));
        doc.Sheets.AddRange(SpreadsheetProfiles.Create(doc,
            [new("Sa\0les", [new(1, ["Am\0ount"]), new(2, ["1\u00002"])])]));

        var error = await Record.ExceptionAsync(async () => Assert.True(await f.Store.FinalizeAsync(lease, doc)));
        Assert.Null(error);
        Assert.Equal(IngestionJobStatus.Ready, (await f.Store.GetJobAsync(lease.JobId))!.Status);
        var persisted = (await f.Store.GetTreeAsync(doc.Id))!;
        Assert.True(persisted.Document.IsActive);
        var root = persisted.Nodes.Single(n => n.Id == doc.Id);
        Assert.Equal("AB", root.SummaryText);
        var meta = DocumentSourceMeta.Deserialize(root.SourceMetaJson)!;
        Assert.Equal("Finance/Accounting", meta.Category);
        Assert.Equal(["sales"], meta.Tags);
        Assert.Equal("Rows", persisted.Nodes.Single(n => n.Id == node).Title);
        var sheet = await f.Db.Set<SpreadsheetSheet>().AsNoTracking().Include(s => s.Rows).SingleAsync();
        Assert.Equal("Sales", sheet.Name);
        Assert.Equal("Amount", Assert.Single(SpreadsheetProfiles.ReadColumns(sheet)).Name);
        Assert.Equal(12m, Assert.Single(SpreadsheetProfiles.ReadCells(Assert.Single(sheet.Rows))).Number);
    }

    [Fact]
    public async Task MockSummaryCleansEvidenceBeforeTruncation()
    {
        using var chat = new MockChatClient();
        using var embeddings = new MockEmbeddingGenerator();
        var prompts = new PromptSession(FixedPromptSource.FromSeed(), NullLogger<PromptSession>.Instance, "Mock", "Mock");
        var service = new DocumentTreeSummaryService(chat, embeddings, true, prompts);
        var doc = new KnowledgeDocument { FileName = "test.pdf", ContentHash = "hash", ContentType = "application/pdf" };
        var chunk = new DocumentChunk { DocumentId = doc.Id, NodeId = doc.Id, Content = new string('a', 999) + "\0Z" };
        var root = Assert.Single(await service.SummarizeRootOnlyAsync([DocumentTreeBuilder.CreateRoot(doc)], [chunk]));
        Assert.EndsWith("Z", root.SummaryText);
    }

    private sealed class TableParser : IDocumentParser
    {
        public bool CanParse(string fileName, string contentType) => true;

        public Task<IReadOnlyList<ParsedSegment>> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ParsedSegment>>(
                [new("Item", 1, "Ro\0ws", SourceMeta: new(Page: 1, Sheet: "Sa\0les", RowStart: 2, RowEnd: 2),
                    Table: new("Sa\0les", [new(1, ["Name"]), new(2, ["Item"])]))]);
    }

    [PostgresFact]
    public async Task IngestCleansChunkTitleAndSheetAlongsideTreeAndProfile()
    {
        using var f = new Fixture();
        var service = new DocumentIngestionService([new TableParser()], new MarkdownAwareTextChunker(),
            f.Embeddings, f.Store, f.Tenant, new IngestionQueue());
        using var input = new MemoryStream([1]);
        var error = await Record.ExceptionAsync(() => service.IngestAsync(input, "doc.pdf", "application/pdf", input.Length));
        Assert.Null(error);
        var chunk = await f.Db.Chunks.AsNoTracking().SingleAsync();
        Assert.Equal("Rows", chunk.SectionTitle);
        Assert.Equal("Sales", DocumentSourceMeta.Deserialize(chunk.SourceMetaJson)?.Sheet);
    }

    [PostgresFact]
    public async Task FailRecoversAfterRollbackWithoutSavingDirtyEntitiesOrReplacingV1()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        var (first, lease1) = await ReserveAsync(f.Store, notebook);
        first.Chunks.Add(new DocumentChunk { DocumentId = first.Id, Content = "previous" });
        first.ChunkCount = 1;
        Assert.True(await f.Store.FinalizeAsync(lease1, first));
        var (second, lease2) = await ReserveAsync(f.Store, notebook);
        Assert.Equal(2, second.Version);
        Assert.False(await f.Store.FailAsync(lease2 with { LeaseId = Guid.NewGuid() }, "stale"));
        // Simulate a faulty writer bypassing normalization so PostgreSQL rolls back the activation of v2.
        second.Nodes.Add(DocumentTreeBuilder.CreateRoot(second) with { SummaryText = "bad\0payload" });
        await Assert.ThrowsAsync<DbUpdateException>(() => f.Store.FinalizeAsync(lease2, second));
        Assert.True(f.Db.ChangeTracker.HasChanges());

        var error = await Record.ExceptionAsync(async () => Assert.True(await f.Store.FailAsync(lease2, "bad payload")));
        Assert.Null(error);
        var job = (await f.Store.GetJobAsync(lease2.JobId))!;
        Assert.Equal(IngestionJobStatus.Failed, job.Status);
        Assert.Null(job.LeaseId);
        Assert.Equal(1, job.Attempts);
        Assert.False(await f.Store.FailAsync(lease2, "late"));
        var failed = (await f.Store.GetAsync(second.Id))!;
        Assert.Equal(DocumentStatus.Failed, failed.Status);
        Assert.False(failed.IsActive);
        Assert.True((await f.Store.GetAsync(first.Id))!.IsActive);
        Assert.Equal("previous", Assert.Single(await f.Store.GetChunksByNotebookAsync(notebook.Id)).Content);
    }

    [PostgresFact]
    public async Task FailCleansErrorForBothJobAndDocument()
    {
        using var f = new Fixture();
        var (doc, lease) = await ReserveAsync(f.Store, await f.Store.EnsureDefaultNotebookAsync());
        var error = await Record.ExceptionAsync(async () => Assert.True(await f.Store.FailAsync(lease, "X\0Y")));
        Assert.Null(error);
        Assert.Equal("XY", (await f.Store.GetJobAsync(lease.JobId))!.ErrorMessage);
        Assert.Equal("XY", (await f.Store.GetAsync(doc.Id))!.ErrorMessage);
    }

    private sealed class PositionEmbeddings : IEmbeddingGenerator<string, Embedding<float>>
    {
        public List<string> Inputs { get; } = [];
        public int Batches { get; private set; }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            Batches++;
            var result = new GeneratedEmbeddings<Embedding<float>>();
            foreach (var value in values)
            {
                Inputs.Add(value);
                var vector = new float[1536];
                vector[0] = Inputs.Count;
                result.Add(new Embedding<float>(vector));
            }
            return Task.FromResult(result);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private const string SalesTable = "<table><tr><th>Item</th><th>Qty</th></tr><tr><td>Cable</td><td>10</td></tr></table>";

    private sealed class PageFixture : IDocumentParser, IOcrPageStorage, IPageOcrService
    {
        private static DocumentSourceMeta Region(int index)
            => new(Page: 2, FigureIndex: index, Bbox: [10 * index, 20, 30, 40], RegionType: "figure");

        public bool CanParse(string fileName, string contentType) => true;

        public Task<IReadOnlyList<ParsedSegment>> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ParsedSegment>>([
                new(SalesTable, 1, "Sales", SourceMeta: new(Page: 1, RegionType: "table")),
                new("Old A", 2, "Figure A", true, 0.8, false, Region(1)),
                new("Old B", 2, "Figure B", true, 0.7, true, Region(2))]);

        public Task<IReadOnlyList<OcrPageImageData>> GetPageImagesAsync(Guid documentId, int pageNumber, CancellationToken ct)
        {
            Assert.Equal(2, pageNumber);
            return Task.FromResult<IReadOnlyList<OcrPageImageData>>([
                new([1], "image/png", Region(1)), new([2], "image/png", Region(2))]);
        }

        public Task<IReadOnlyList<OcrResult>> ExtractPageAsync(
            IReadOnlyList<OcrPageImageData> images, string contextHint, bool bypassCache, CancellationToken ct)
        {
            Assert.True(bypassCache);
            Assert.Equal(2, images.Count);
            return Task.FromResult<IReadOnlyList<OcrResult>>([new("New A", 0.95), new("New B", 0.45)]);
        }

        public Task<OcrResult> ExtractMarkdownAsync(byte[] bytes, string mimeType, string contextHint, CancellationToken ct)
            => throw new NotSupportedException();

        public Task SavePageImagesAsync(Guid id, int pageNumber, IReadOnlyList<OcrPageImageData> images, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<int>> ListStoredPageNumbersAsync(Guid id, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<int>>([2]);

        public Task DeleteDocumentPagesAsync(Guid id, CancellationToken ct) => Task.CompletedTask;
    }

    [PostgresFact]
    public async Task IngestAndReOcrKeepChunkVectorsRegionsAndUnchangedTableReferences()
    {
        using var f = new Fixture();
        using var embeddings = new PositionEmbeddings();
        var pages = new PageFixture();
        DocumentIngestionService Service(string signature) => new([pages], new MarkdownAwareTextChunker(),
            embeddings, f.Store, f.Tenant, new IngestionQueue(), pages, pages, f.Store,
            embeddingPolicy: new(false, ModelSignature: signature));
        using var input = new MemoryStream([1, 2]);
        var service = Service("v1");
        var doc = (await service.IngestAsync(input, "multi.pdf", "application/pdf", input.Length)).Document;
        var original = await f.Db.Chunks.AsNoTracking().OrderBy(c => c.ChunkIndex).ToListAsync();
        Assert.Equal([SalesTable, "Old A", "Old B"], original.Select(c => c.Content));
        Assert.Equal([1f, 2f, 3f], original.Select(c => c.Embedding!.ToArray()[0]));
        Assert.Equal([false, true, true], original.Select(c => c.IsOcr));
        Assert.Equal([false, false, true], original.Select(c => c.NeedsReview));
        Assert.Equal(doc.Chunks.Select(c => c.Id), original.Select(c => c.Id));
        Assert.All(original, c => Assert.NotNull(c.NodeId));

        f.Db.ChangeTracker.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service("v2").ReOcrPageAsync(doc.Id, 2));
        Assert.Equal(original.Select(c => c.Id), (await f.Store.ListChunksByDocumentAsync(doc.Id)).Select(c => c.Id));
        Assert.Equal(3, embeddings.Inputs.Count);

        var refreshed = Assert.IsType<ReOcrPageResult>(await service.ReOcrPageAsync(doc.Id, 2));
        Assert.Equal(0.45, refreshed.Confidence);
        Assert.True(refreshed.NeedsReview);
        var current = await f.Db.Chunks.AsNoTracking().OrderBy(c => c.ChunkIndex).ToListAsync();
        Assert.Equal([SalesTable, "New A", "New B"], current.Select(c => c.Content));
        Assert.Equal([0, 1, 2], current.Select(c => c.ChunkIndex));
        Assert.Equal([1f, 4f, 5f], current.Select(c => c.Embedding!.ToArray()[0]));
        Assert.Equal([1, 2, 2], current.Select(c => c.PageNumber!.Value));
        Assert.Equal([false, true, true], current.Select(c => c.IsOcr));
        Assert.Equal([false, false, true], current.Select(c => c.NeedsReview));
        Assert.Equal(original.Select(c => c.NodeId), current.Select(c => c.NodeId));
        Assert.Equal(original.Select(c => c.SourceMetaJson), current.Select(c => c.SourceMetaJson));
        Assert.Equal(original[0].Id, current[0].Id);
        Assert.Equal(refreshed.UpdatedChunks.Select(c => c.Id), current.Skip(1).Select(c => c.Id));
        Assert.Equal(current[0].NodeId, (await f.Db.Set<SpreadsheetRow>().AsNoTracking().SingleAsync()).NodeId);
    }

    [Fact]
    public async Task TreeSummariesUseOrderedEvidenceAndAttachBatchedVectorsToTheOriginalNodes()
    {
        var doc = Document(new Notebook { Title = "Test" }, "guide.md");
        var tree = new DocumentTreeBuilder(doc);
        var chapter = new DocumentBranch("chapter", DocumentNodeType.Chapter, "Chapter");
        var chapterId = tree.Add(new("intro", null, "Chapter", TreePath: [chapter]), 0);
        var a = tree.Add(new("A", null, "First", TreePath: [chapter, new("a", DocumentNodeType.Section, "First")]), 1);
        var b = tree.Add(new("B", null, "Second", TreePath: [chapter, new("b", DocumentNodeType.Section, "Second")]), 2);
        var nodes = tree.Build().Reverse().Select(n => n.Id == b
            ? n with { SummaryText = "saved", SummaryEmbedding = [42f] }
            : n.Id == a ? n with { SummaryText = "missing vector" } : n).ToArray();
        DocumentChunk Chunk(Guid node, int index, string text)
            => new() { DocumentId = doc.Id, NodeId = node, ChunkIndex = index, Content = text };
        DocumentChunk[] chunks = [Chunk(b, 3, "B"), Chunk(a, 2, "A2"), Chunk(a, 1, "A1"), Chunk(chapterId, 0, "intro")];
        using var chat = new ScriptedChat("unexpected");
        using var embeddings = new PositionEmbeddings();
        using var pinned = new PositionEmbeddings();
        var prompts = new PromptSession(FixedPromptSource.FromSeed(), NullLogger<PromptSession>.Instance, "Mock", "Mock");
        var service = new DocumentTreeSummaryService(chat, embeddings, false, prompts,
            isMockResolver: _ => ValueTask.FromResult(true));

        var rootOnly = await service.SummarizeRootOnlyAsync(nodes, chunks);
        Assert.Equal("intro\nmissing vector\nsaved", rootOnly.Single(n => n.Id == doc.Id).SummaryText);
        Assert.Equal(nodes.Take(3), rootOnly.Take(3));
        Assert.Single(embeddings.Inputs);
        var result = await service.SummarizeAsync(nodes, chunks, embeddingOverride: pinned,
            policyOverride: new EmbeddingPolicy(false, MaxBatchInputs: 2));
        Assert.Equal(nodes.Select(n => n.Id), result.Select(n => n.Id));
        Assert.Equal(["A1\nA2", "intro\nA1\nA2\nsaved", "intro\nA1\nA2\nsaved"], pinned.Inputs);
        Assert.Equal(2, pinned.Batches);
        Assert.Equal([42f, 1f, 2f, 3f], result.Select(n => n.SummaryEmbedding![0]));
        Assert.Equal(result, await service.SummarizeAsync(result, chunks));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.SummarizeAsync(nodes, chunks, new CancellationToken(canceled: true)));
        Assert.Single(embeddings.Inputs);
        Assert.Equal(0, chat.Calls);
    }

    [Fact]
    public async Task JsonTreeSummariesBoundInputAndOutputAndEnrichOnlyTheRoot()
    {
        var doc = Document(new Notebook { Title = "Test" }, "guide.md");
        var tree = new DocumentTreeBuilder(doc);
        var child = tree.Add(new("text", null, "Child"), 0);
        var chunk = new DocumentChunk { DocumentId = doc.Id, NodeId = child, Content = new string('X', 6100) };
        var response = System.Text.Json.JsonSerializer.Serialize(new
        {
            summary = new string('Y', 1020), category = "finance", tags = new[] { "tax", "TAX", "vat" }
        });
        using var chat = new ScriptedChat(response);
        using var embeddings = new PositionEmbeddings();
        var prompts = new PromptSession(FixedPromptSource.FromSeed(), NullLogger<PromptSession>.Instance, "Mock", "Mock");
        var service = new DocumentTreeSummaryService(chat, embeddings, false, prompts);

        var result = await service.SummarizeAsync(tree.Build(), [chunk]);

        Assert.Equal(2, chat.Calls);
        Assert.Contains(new string('X', 6000), chat.Requests[0]);
        Assert.DoesNotContain(new string('X', 6001), chat.Requests[0]);
        Assert.Contains(new string('Y', 1000), chat.Requests[1]);
        Assert.All(result, node => Assert.Equal(new string('Y', 1000), node.SummaryText));
        var meta = DocumentSourceMeta.Deserialize(result[0].SourceMetaJson);
        Assert.Equal("Finance/Accounting", meta?.Category);
        Assert.Equal(["tax", "vat"], meta!.Tags);
        Assert.Null(DocumentSourceMeta.Deserialize(result[1].SourceMetaJson)?.Category);
        Assert.Null(DocumentSourceMeta.Deserialize(result[1].SourceMetaJson)?.Tags);
        Assert.Equal(1, embeddings.Batches);
        Assert.Equal(new string('Y', 1000), embeddings.Inputs[0]);
        Assert.Equal(("Finance/Accounting | tax, vat: " + new string('Y', 1000))[..1000], embeddings.Inputs[1]);
    }
}
