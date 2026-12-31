using System.Runtime.CompilerServices;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocMind.IntegrationTests;

public sealed class V3Wave1And2ATests
{
    private sealed class Fixture : IDisposable
    {
        private readonly TestPostgresDatabase _database = TestPostgresDatabase.Create();
        public MutableTenantContext Tenant { get; } = new();
        public DocMindDbContext Db { get; }
        public PostgresDocumentStore Store { get; }
        public MockEmbeddingGenerator Embeddings { get; } = new();
        public PromptSession Prompts { get; } = new(FixedPromptSource.FromSeed(), NullLogger<PromptSession>.Instance, "Mock", "Mock");

        public Fixture()
        {
            Tenant.Set(Guid.NewGuid(), null, "System", true);
            var options = new DbContextOptionsBuilder<DocMindDbContext>()
                .UseNpgsql(_database.ConnectionString, postgres => postgres.UseVector()).Options;
            Db = new DocMindDbContext(options, Tenant);
            Store = new PostgresDocumentStore(Db, Tenant);
        }

        public RagChatService Chat(ScriptedChat client, int budget, IReranker? reranker = null,
            IParallelRetrieval? parallel = null, IStructuredTableQueryService? tables = null)
            => new(Embeddings, client, Store, reranker ?? new NoOpReranker(), Tenant, Prompts,
                Store, tableQuery: tables, ragPolicy: new RagContextPolicy(FullContextMaxTokens: budget),
                agentPlanner: new AgentPlanner(client, Prompts), parallel: parallel);

        public void Dispose()
        {
            Embeddings.Dispose();
            Db.Dispose();
            _database.Dispose();
        }
    }

    private sealed class ScriptedChat(string response) : DelegatingChatClient(new MockChatClient())
    {
        public int Calls { get; private set; }
        public List<string> Requests { get; } = [];
        public int Streams { get; private set; }
        public string References { get; private set; } = "";

        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            Requests.Add(messages.Last().Text);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, response)));
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Streams++;
            References = messages.ElementAt(1).Text;
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Tổng quan [1] [2] [3] [4] [5]");
        }
    }

    private static KnowledgeDocument Document(Notebook notebook, string name) => new()
    {
        TenantId = notebook.TenantId, NotebookId = notebook.Id, FileName = name,
        ContentType = "application/octet-stream", ContentHash = Guid.NewGuid().ToString("N"),
        LogicalDocKey = name.ToUpperInvariant(), Status = DocumentStatus.Indexed
    };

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

    private sealed class CountingReranker : IReranker
    {
        public bool IsEnabled => true;
        public int Calls { get; private set; }
        public Task<RerankOutcome> RerankAsync(string query, IReadOnlyList<RetrievalResult> candidates,
            int topK, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new RerankOutcome(candidates.Reverse().ToArray(), 27, true, false));
        }
    }

    private sealed class CountingTables : IStructuredTableQueryService
    {
        public int Calls { get; private set; }
        public Task<StructuredTableAnswer?> TryAnswerAsync(string query, RetrievalScope scope, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult<StructuredTableAnswer?>(null);
        }
    }

    private static async Task<(IReadOnlyList<Citation> Citations, RetrievalMetrics Metrics, string Text)> AskAsync(
        RagChatService chat, ChatRequest request)
    {
        var events = new List<ChatStreamEvent>();
        await foreach (var item in chat.StreamAnswerAsync(request, "Mock")) events.Add(item);
        Assert.DoesNotContain(events, e => e.Type == "error");
        var citations = Assert.Single(events, e => e.Type == "citations");
        return (citations.Citations!, Assert.Single(events, e => e.Type == "done").Metrics!,
            string.Concat(events.Select(e => e.Delta)));
    }

    private static async Task AddFileAsync(PostgresDocumentStore store, Notebook notebook, string file, int count)
    {
        var doc = Document(notebook, file);
        doc.Nodes.Add(DocumentTreeBuilder.CreateRoot(doc) with { SummaryText = $"Summary {file}" });
        for (var i = 0; i < count; i++)
            doc.Chunks.Add(new DocumentChunk
            {
                DocumentId = doc.Id, NodeId = doc.Id, ChunkIndex = i, Content = $"Raw passage {file} {i}", TokenEstimate = 8
            });
        doc.ChunkCount = count;
        await store.SaveAsync(doc);
    }

    private const string MixedPlan = """
        {"steps":[{"tool":"get_document_overview"},{"tool":"query_tables"},{"tool":"search_documents"}]}
        """;

    [PostgresFact]
    public async Task PureInventoryBypassesPlannerRerankerAndFullContextButStillStreamsFiveSummaries()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        string[] names = ["01_form.pdf", "02_paper.pdf", "03_nist.pdf", "04_budget.xlsx", "05_notes.md"];
        foreach (var file in names.Reverse()) await AddFileAsync(f.Store, notebook, file, 6);
        var reranker = new CountingReranker();
        var tables = new CountingTables();
        using var client = new ScriptedChat(MixedPlan);
        var chat = f.Chat(client, 40000, reranker, tables: tables);
        var result = await AskAsync(chat, new(
            "Trong các tài liệu mình vừa tải lên có những gì? Tóm tắt ngắn gọn từng tài liệu giúp mình.",
            NotebookId: notebook.Id, TopK: 5));
        Assert.Equal(0, client.Calls);
        Assert.Equal(0, reranker.Calls);
        Assert.Equal(0, tables.Calls);
        Assert.Equal("Overview", result.Metrics.ContextStrategy);
        Assert.Equal(5, result.Metrics.CandidateCount);
        Assert.Equal(0, result.Metrics.RerankMs);
        Assert.False(result.Metrics.FullContextUsed);
        Assert.Equal(names, result.Citations.Select(c => c.FileName));
        Assert.Equal([1, 2, 3, 4, 5], result.Citations.Select(c => c.Index));
        Assert.Equal(1, client.Streams);
        Assert.Equal("Tổng quan [1] [2] [3] [4] [5]", result.Text);
        var passages = ReferenceDataFormat.TryParse(client.References)!;
        Assert.Equal(names.Select(n => $"Summary {n}"), passages.Select(p => p.Content));
        Assert.DoesNotContain("Raw passage", client.References);
        Assert.All(result.Citations, c => Assert.StartsWith("Raw passage", c.Snippet));
    }

    [PostgresFact]
    public async Task InventoryCanSpecifySummaryLengthOrLanguageWithoutRequestingSpecificEvidence()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        await AddFileAsync(f.Store, notebook, "notes.md", 3);
        using var client = new ScriptedChat(MixedPlan);
        var chat = f.Chat(client, 40000);
        foreach (var query in new[]
        {
            "Tóm tắt các tài liệu, mỗi file 1–2 câu bằng tiếng Việt.",
            "List all files with a brief summary of each.",
            "Tổng quan các tài liệu trong notebook này."
        })
        {
            var result = await AskAsync(chat, new(query, NotebookId: notebook.Id));
            Assert.Equal("Overview", result.Metrics.ContextStrategy);
            Assert.Single(result.Citations);
        }
        Assert.Equal(0, client.Calls);
    }

    [PostgresFact]
    public async Task InventoryFallsBackToScopedEvidenceWhenSelectedNodeHasNoSummary()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        var doc = Document(notebook, "manual.pdf");
        var tree = new DocumentTreeBuilder(doc);
        var other = tree.Add(new("Outside", 1, "Other"), 0);
        var selected = tree.Add(new("Selected", 2, "Allowed"), 1);
        doc.Nodes.AddRange(tree.Build().Select(n => n.Id == doc.Id ? n with { SummaryText = "Outside summary" } : n));
        doc.Chunks.Add(new DocumentChunk { DocumentId = doc.Id, NodeId = other, ChunkIndex = 0, Content = "Outside" });
        doc.Chunks.Add(new DocumentChunk { DocumentId = doc.Id, NodeId = selected, ChunkIndex = 1, Content = "Selected" });
        doc.ChunkCount = 2;
        await f.Store.SaveAsync(doc);
        using var client = new ScriptedChat(MixedPlan);
        var result = await AskAsync(f.Chat(client, 40000), new("Tóm tắt các tài liệu",
            NotebookId: notebook.Id, SelectedNodeIds: [selected]));
        Assert.Equal(0, client.Calls);
        Assert.Equal(doc.Chunks[1].Id, Assert.Single(result.Citations).ChunkId);
        Assert.Equal("Selected", Assert.Single(ReferenceDataFormat.TryParse(client.References)!).Content);
        Assert.DoesNotContain("Outside", client.References);
    }

    [PostgresFact]
    public async Task MixedOverviewStillRunsPlannerTableAndSearch()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        await AddFileAsync(f.Store, notebook, "budget.xlsx", 6);
        var tables = new CountingTables();
        using var client = new ScriptedChat(MixedPlan);
        var chat = f.Chat(client, 40000, new CountingReranker(), tables: tables);
        string[] queries =
        [
            "Trong các file có những gì và tổng chi phí là bao nhiêu?",
            "Tóm tắt các tài liệu và quy đổi USD sang VND theo tỷ giá 25000",
            "Tóm tắt các file về mã SKU-123 và SKU-456",
            "Tóm tắt các tài liệu về mục 9a",
            "Summarize the documents and compare their prices"
        ];
        foreach (var query in queries)
        {
            var result = await AskAsync(chat, new(query, NotebookId: notebook.Id));
            Assert.True(result.Metrics.FullContextUsed, query);
            Assert.Contains("Raw passage", client.References);
        }
        Assert.Equal(queries.Length, client.Calls);
        Assert.Equal(queries.Length, tables.Calls);
    }

    [PostgresFact]
    public async Task MixedOverviewDoesNotEvictCalculationFromAFullPlannerSchedule()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        await AddFileAsync(f.Store, notebook, "a.pdf", 2);
        await AddFileAsync(f.Store, notebook, "b.pdf", 2);
        var tables = new CountingTables();
        using var client = new ScriptedChat("""
            {"steps":[{"tool":"search_documents","fileName":"a.pdf"},
                      {"tool":"search_documents","fileName":"b.pdf"},{"tool":"query_tables"}]}
            """);
        var result = await AskAsync(f.Chat(client, 40000, tables: tables),
            new("Trong các file có những gì và tổng chi phí bao nhiêu?", NotebookId: notebook.Id));
        Assert.Equal(1, tables.Calls);
        Assert.Equal(2, result.Citations.Count(c => c.FileName == "a.pdf"));
        Assert.Equal(2, result.Citations.Count(c => c.FileName == "b.pdf"));
    }

    [PostgresFact]
    public async Task NamedOverviewChecksBeyondTwentyPlannerSources()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        for (var i = 0; i < 20; i++) await AddFileAsync(f.Store, notebook, $"file{i:D2}.pdf", 1);
        await AddFileAsync(f.Store, notebook, "zebra.pdf", 1);
        using var client = new ScriptedChat("""{"steps":[{"tool":"get_document_overview","fileName":"zebra.pdf"}]}""");
        var result = await AskAsync(f.Chat(client, 40000), new("Trong các file hãy tóm tắt zebra.pdf", NotebookId: notebook.Id));
        Assert.Equal(1, client.Calls);
        Assert.Equal("zebra.pdf", Assert.Single(result.Citations).FileName);
    }

    [PostgresFact]
    public async Task GreetingsSkipRetrievalAndGeneration()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        using var client = new ScriptedChat(MixedPlan);
        var chat = f.Chat(client, 40000);
        foreach (var greeting in new[] { "Xin chào bạn!", "Hello there!" })
        {
            var result = await AskAsync(chat, new(greeting, NotebookId: notebook.Id));
            Assert.Empty(result.Citations);
            Assert.Contains("DocMind", result.Text);
        }
        Assert.Equal(0, client.Calls);
        Assert.Equal(0, client.Streams);
    }

    [PostgresFact]
    public async Task DisabledAndEmptyPlansUseTheSameAutomaticRoutes()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        await AddFileAsync(f.Store, notebook, "budget.xlsx", 3);
        foreach (var enabled in new[] { false, true })
        {
            using var client = new ScriptedChat("""{"steps":[]}""");
            var tables = new CountingTables();
            var reranker = new CountingReranker();
            var chat = new RagChatService(f.Embeddings, client, f.Store, reranker, f.Tenant, f.Prompts,
                f.Store, tableQuery: tables, ragPolicy: new RagContextPolicy(FullContextMaxTokens: 40000),
                agentPlanner: new AgentPlanner(client, f.Prompts, _ => ValueTask.FromResult(enabled)));

            var named = await AskAsync(chat, new("Trong các file tóm tắt budget.xlsx", NotebookId: notebook.Id));
            Assert.Equal("Overview", named.Metrics.ContextStrategy);
            Assert.Single(named.Citations);
            Assert.Equal(0, tables.Calls);
            Assert.Equal(1, reranker.Calls);
            Assert.Equal(27, named.Metrics.RerankMs);

            var mixed = await AskAsync(chat, new("Tóm tắt các file và tính tổng chi phí", NotebookId: notebook.Id));
            Assert.Equal("FullContext", mixed.Metrics.ContextStrategy);
            Assert.Equal(3, mixed.Citations.Count);
            Assert.Equal(1, tables.Calls);
            Assert.Equal(2, reranker.Calls);

            var ordinary = await AskAsync(chat, new("How much is the budget?", NotebookId: notebook.Id));
            Assert.Equal("FullContext", ordinary.Metrics.ContextStrategy);
            Assert.Equal(3, ordinary.Citations.Count);
            Assert.Equal(2, tables.Calls);
            Assert.Equal(2, reranker.Calls);
            Assert.Equal(enabled ? 3 : 0, client.Calls);
            Assert.Equal(3, client.Streams);
        }
    }

    [PostgresFact]
    public async Task EmptyTableFilterSkipsCalculationButSearchFallsBackOnlyToSelection()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        await AddFileAsync(f.Store, notebook, "allowed.pdf", 2);
        await AddFileAsync(f.Store, notebook, "other.pdf", 1);
        var sources = await f.Store.SourcesAsync(new(notebook.Id, null, null, null), CancellationToken.None);
        var selected = sources.Single(s => s.FileName == "allowed.pdf");
        var tables = new CountingTables();
        using var client = new ScriptedChat("""
            {"steps":[{"tool":"query_tables","fileName":"other.pdf"},
                      {"tool":"search_documents","fileName":"other.pdf"}]}
            """);
        var result = await AskAsync(f.Chat(client, 40000, tables: tables),
            new("Compare the expenses", NotebookId: notebook.Id, DocumentIds: [selected.Id]));
        Assert.Equal(0, tables.Calls);
        Assert.Equal(1, client.Calls);
        Assert.Equal(2, result.Citations.Count);
        Assert.All(result.Citations, c => Assert.Equal(selected.Id, c.DocumentId));
        Assert.False(result.Metrics.RerankFallback);
        Assert.False(result.Metrics.Abstained);
        Assert.DoesNotContain("other.pdf", client.References);
    }

    [PostgresFact]
    public async Task GreetingAndFollowUpPersistLinkedTurnsBeforeDoneAndKeepAllStreamCitations()
    {
        using var f = new Fixture();
        var notebook = await f.Store.EnsureDefaultNotebookAsync();
        await AddFileAsync(f.Store, notebook, "book.pdf", 43);
        using var client = new ScriptedChat("""{"steps":[{"tool":"search_documents"}]}""");
        var chat = f.Chat(client, 40000);
        Guid? sessionId = null;
        foreach (var query in new[] { "Xin chào bạn!", "Xin chào bạn, giá bao nhiêu?" })
        {
            f.Db.ChangeTracker.Clear();
            var greeting = sessionId is null;
            var events = new List<ChatStreamEvent>();
            await foreach (var ev in chat.StreamAnswerAsync(new(query, NotebookId: notebook.Id, SessionId: sessionId), "Mock"))
            {
                events.Add(ev);
                if (ev.Type != "done") continue;
                sessionId ??= ev.SessionId;
                Assert.NotNull(sessionId);
                Assert.NotNull(ev.MessageId);
                var saved = await f.Store.ListChatMessagesAsync(sessionId.Value);
                Assert.Equal(greeting ? 2 : 4, saved.Count);
                var reply = Assert.Single(saved, m => m.Id == ev.MessageId);
                var question = Assert.Single(saved, m => m.Id == reply.InReplyToId);
                Assert.Equal("user", question.Role);
                Assert.Equal(query, question.Content);
                Assert.Equal("assistant", reply.Role);
                Assert.Equal(string.Concat(events.Select(e => e.Delta)), reply.Content);
                Assert.Equal(EmbeddingBatchExecutor.EstimateTokens(reply.Content), reply.TokenEstimate);
                Assert.All(saved, m => Assert.Equal(f.Tenant.TenantId, m.TenantId));
                Assert.Equal(ev.Metrics, System.Text.Json.JsonSerializer.Deserialize<RetrievalMetrics>(
                    reply.MetricsJson!, System.Text.Json.JsonSerializerOptions.Web));
                if (greeting) Assert.Equal("[]", reply.CitationsJson);
                var persisted = System.Text.Json.JsonSerializer.Deserialize<Citation[]>(reply.CitationsJson!,
                    System.Text.Json.JsonSerializerOptions.Web)!;
                Assert.Equal(Enumerable.Range(1, greeting ? 0 : 24), persisted.Select(c => c.Index));
            }
            Assert.Equal("citations", events[0].Type);
            Assert.Equal("done", events[^1].Type);
            Assert.All(events, e => Assert.Equal(sessionId, e.SessionId));
            Assert.NotEmpty(events[1..^1]);
            Assert.All(events[1..^1], e => Assert.Equal("token", e.Type));
            Assert.Equal(Enumerable.Range(1, greeting ? 0 : 43), events[0].Citations!.Select(c => c.Index));
        }
        Assert.Equal(1, client.Calls);
        Assert.Equal(1, client.Streams);
    }

    private sealed class StreamProbe(params ChatResponseUpdate[] updates) : DelegatingChatClient(new MockChatClient())
    {
        public int OpeningFailures { get; init; }
        public bool FailAfterUpdates { get; init; }
        public bool WaitForCancellation { get; init; }
        public int Opened { get; private set; }
        public int Disposed { get; private set; }
        public CancellationToken ProviderToken { get; private set; }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Opened++;
            ProviderToken = cancellationToken;
            try
            {
                if (Opened <= OpeningFailures)
                    throw new HttpRequestException("Overloaded", null, System.Net.HttpStatusCode.ServiceUnavailable);
                foreach (var update in updates) yield return update;
                if (FailAfterUpdates)
                    throw new HttpRequestException("Rate limited", null, System.Net.HttpStatusCode.TooManyRequests);
                if (WaitForCancellation)
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            finally { Disposed++; }
        }
    }

    private sealed class RetryClock : TimeProvider
    {
        public int Delays { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays++;
            return TimeProvider.System.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    private static RagChatService StreamingChat(Fixture f, StreamProbe probe, TimeProvider? clock = null)
        => new(f.Embeddings, probe, f.Store, new NoOpReranker(), f.Tenant, f.Prompts, f.Store,
            ragPolicy: new(FullContextMaxTokens: 40000, CloudFirstTokenTimeoutSec: 1), timeProvider: clock);

    [PostgresFact]
    public async Task StreamRecordsFirstVisibleTextOnlyOnceIncludingFlushAndCombinesUsage()
    {
        using var f = new Fixture();
        var book = await f.Store.EnsureDefaultNotebookAsync();
        await AddFileAsync(f.Store, book, "guide.pdf", 1);
        var request = new ChatRequest("Explain the guide", NotebookId: book.Id);
        var measurements = new List<double>();
        var currentTest = new AsyncLocal<bool> { Value = true };
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument == DocMindTelemetry.FirstTokenDurationMs) owner.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, value, _, _) =>
        {
            if (currentTest.Value) measurements.Add(value);
        });
        listener.Start();
        using var empty = new StreamProbe();
        var noText = await AskAsync(StreamingChat(f, empty), request);
        Assert.Empty(noText.Text);
        Assert.Null(noText.Metrics.TtftMs);
        Assert.NotNull(noText.Metrics.GenerationMs);
        Assert.Empty(measurements);
        Assert.Equal(1, empty.Disposed);

        static ChatResponseUpdate Usage(long count) => new()
        {
            Contents = [new UsageContent(new UsageDetails { CachedInputTokenCount = count })]
        };
        using var tail = new StreamProbe(Usage(3), new(ChatRole.Assistant, "["),
            new(ChatRole.Assistant, "1]"), Usage(5));
        var flushed = await AskAsync(StreamingChat(f, tail), request);
        Assert.Equal("[1]", flushed.Text);
        Assert.Equal(8, flushed.Metrics.CachedInputTokens);
        Assert.Equal(flushed.Metrics.TtftMs!.Value, Assert.Single(measurements));
        Assert.Equal(1, tail.Disposed);
        measurements.Clear();

        var clock = new RetryClock();
        using var retries = new StreamProbe(new(ChatRole.Assistant, "One "), new(ChatRole.Assistant, "[1"),
            new(ChatRole.Assistant, "] two [9]")) { OpeningFailures = 3 };
        var success = await AskAsync(StreamingChat(f, retries, clock), request);
        Assert.Equal("One [1] two ", success.Text);
        Assert.Equal(success.Metrics.TtftMs!.Value, Assert.Single(measurements));
        Assert.Equal(4, retries.Opened);
        Assert.Equal(4, retries.Disposed);
        Assert.Equal(3, clock.Delays);
    }

    [PostgresFact]
    public async Task StreamStopsAfterFourAttemptsOrFirstEventAndDoesNotPersistIncompleteTurns()
    {
        using var f = new Fixture();
        var book = await f.Store.EnsureDefaultNotebookAsync();
        await AddFileAsync(f.Store, book, "guide.pdf", 1);
        var request = new ChatRequest("Explain the guide", NotebookId: book.Id);
        foreach (var scenario in new[] { "exhausted", "metadata", "partial", "cancel", "timeout" })
        {
            var clock = new RetryClock();
            using var probe = scenario switch
            {
                "exhausted" => new StreamProbe { OpeningFailures = 5 },
                "metadata" => new StreamProbe(new ChatResponseUpdate()) { FailAfterUpdates = true },
                "partial" => new StreamProbe(new ChatResponseUpdate(ChatRole.Assistant, "first")) { FailAfterUpdates = true },
                "cancel" => new StreamProbe(new ChatResponseUpdate(ChatRole.Assistant, "first")) { WaitForCancellation = true },
                _ => new StreamProbe { WaitForCancellation = true }
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var events = new List<ChatStreamEvent>();
            var error = await Record.ExceptionAsync(async () =>
            {
                await foreach (var ev in StreamingChat(f, probe, clock).StreamAnswerAsync(request, "Mock", cts.Token))
                {
                    events.Add(ev);
                    if (scenario == "cancel" && ev.Type == "token") cts.Cancel();
                }
            });
            if (scenario == "cancel")
            {
                Assert.IsAssignableFrom<OperationCanceledException>(error);
                Assert.True(probe.ProviderToken.IsCancellationRequested);
            }
            else if (scenario == "timeout")
                Assert.Contains("5s", Assert.IsType<TimeoutException>(error).Message);
            else
                Assert.IsType<HttpRequestException>(error);

            Assert.Equal(scenario == "exhausted" ? 4 : 1, probe.Opened);
            Assert.Equal(probe.Opened, probe.Disposed);
            Assert.Equal(probe.Opened - 1, clock.Delays);
            Assert.Equal("citations", events[0].Type);
            Assert.DoesNotContain(events, e => e.Type == "done");
            Assert.Equal(scenario is "partial" or "cancel" ? "first" : "", string.Concat(events.Select(e => e.Delta)));
            Assert.Empty(await f.Store.ListChatMessagesAsync(events[0].SessionId!.Value));
        }
    }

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
