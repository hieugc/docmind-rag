using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.AI;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace DocMind.IntegrationTests;

public sealed class DocumentTreeTests
{
    private const string BroadOffersQuery = "Give an overview of Offers Friday";
    private const string BroadInterviewQuery = "Summarize Interview Wednesday";

    private const string Source = """
        # Hiring
        Applicant policy and job descriptions are guidance.

        ## Interview
        The interview panel meets every Wednesday.
        ## Offers
        The offer is approved by finance.
        ~~~text
        # This is inside a code fence
        ~~~
        """;

    [Fact]
    public async Task TreeScopeAndLegacyRebuildWorkThroughApi()
    {
        using var factory = new DocMindWebFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var ingestion = scope.ServiceProvider.GetRequiredService<DocumentIngestionService>();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var bytes = Encoding.UTF8.GetBytes(Source);
        var doc = (await ingestion.IngestAsync(new MemoryStream(bytes), "hiring.md", "text/markdown", bytes.Length)).Document;

        var tree = await client.GetFromJsonAsync<JsonElement>($"/api/documents/{doc.Id}/tree");
        var nodes = tree.GetProperty("nodes").EnumerateArray().ToArray();
        var interview = Assert.Single(nodes, node => node.GetProperty("title").GetString() == "Interview"
            && node.GetProperty("nodeType").GetString() == "Section");
        Assert.DoesNotContain(nodes, node => node.GetProperty("title").GetString()!.Contains("inside a code fence"));
        var interviewId = interview.GetProperty("id").GetGuid();

        using var chat = await client.PostAsJsonAsync("/api/chat/stream",
            new ChatRequest("Summarize the interview", SelectedNodeIds: [interviewId]));
        chat.EnsureSuccessStatusCode();
        var answer = await chat.Content.ReadAsStringAsync();
        Assert.Contains("Wednesday", answer);
        Assert.DoesNotContain("approved by finance", answer);
        using var invalid = await client.PostAsJsonAsync("/api/chat/stream",
            new ChatRequest("Interview", SelectedNodeIds: [Guid.NewGuid()]));
        Assert.Contains("source tree selection is unavailable", await invalid.Content.ReadAsStringAsync());

        var legacy = new KnowledgeDocument
        {
            TenantId = doc.TenantId,
            NotebookId = doc.NotebookId,
            FileName = "legacy.md",
            ContentType = "text/markdown",
            ContentHash = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            FileSizeBytes = bytes.Length,
            Status = DocumentStatus.Indexed,
            ChunkCount = 1
        };
        var vector = (await new MockEmbeddingGenerator(1536).GenerateVectorAsync("The interview panel meets every Wednesday.")).ToArray();
        legacy.Chunks.Add(new DocumentChunk
        {
            DocumentId = legacy.Id,
            Content = "The interview panel meets every Wednesday.",
            SectionTitle = "Interview",
            Embedding = vector
        });
        await store.SaveAsync(legacy);

        var legacyTree = await client.GetFromJsonAsync<JsonElement>($"/api/documents/{legacy.Id}/tree");
        Assert.True(legacyTree.GetProperty("synthetic").GetBoolean());
        Assert.Equal(legacy.Id, Assert.Single(legacyTree.GetProperty("nodes").EnumerateArray()).GetProperty("id").GetGuid());
        var legacyHits = await store.HybridSearchAsync("Wednesday", vector, 5, selectedNodeIds: [legacy.Id]);
        Assert.Equal(legacy.Id, Assert.Single(legacyHits).DocumentId);

        using var noOriginal = await client.PostAsync($"/api/documents/{legacy.Id}/rebuild-tree", null);
        Assert.Equal(HttpStatusCode.Conflict, noOriginal.StatusCode);
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(bytes), "file", "legacy.md");
        using var rebuilt = await client.PostAsync($"/api/documents/{legacy.Id}/rebuild-tree", form);
        Assert.Equal(HttpStatusCode.Accepted, rebuilt.StatusCode);
        var after = await client.GetFromJsonAsync<JsonElement>($"/api/documents/{legacy.Id}/tree");
        Assert.False(after.GetProperty("synthetic").GetBoolean());
        Assert.Single(await store.ListChunksByDocumentAsync(legacy.Id));
    }

    [Fact]
    public async Task HybridPdfReOcrInvalidatesAndRecomputesAncestors()
    {
        using var factory = new DocMindWebFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(
            services => services.RemoveAll<IHostedService>()));
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var ingestion = services.GetRequiredService<DocumentIngestionService>();
        var store = services.GetRequiredService<IDocumentTreeStore>();
        var pdf = IngestionSecurityTests.CreateHybridPdf();
        var doc = (await ingestion.IngestAsync(new MemoryStream(pdf), "hybrid-tree.pdf", "application/pdf", pdf.Length)).Document;
        var before = Assert.IsType<DocumentTreeSnapshot>(await store.GetTreeAsync(doc.Id));
        var figure = Assert.Single(before.Nodes, node => node.NodeType == DocumentNodeType.Figure);
        var page = Assert.Single(before.Nodes, node => node.NodeType == DocumentNodeType.Page);
        Assert.Equal(page.Id, figure.ParentId);
        var meta = DocumentSourceMeta.Deserialize(figure.SourceMetaJson);
        Assert.NotNull(meta?.FigureUrl);
        Assert.NotNull(page.SummaryEmbedding);
        Assert.NotNull(before.Nodes[0].SummaryText);
        var nativeId = Assert.Single(before.Chunks, chunk => !chunk.IsOcr).Id;

        Assert.NotNull(await ingestion.ReOcrPageAsync(doc.Id, 1));
        var stale = Assert.IsType<DocumentTreeSnapshot>(await store.GetTreeAsync(doc.Id));
        Assert.True(stale.Document.SummaryPending);
        Assert.Null(stale.Nodes[0].SummaryText);
        Assert.Null(Assert.Single(stale.Nodes, node => node.Id == page.Id).SummaryEmbedding);
        Assert.Contains(stale.Chunks, chunk => chunk.Id == nativeId);
        Assert.Equal(figure.Id, Assert.Single(stale.Chunks, chunk => chunk.IsOcr).NodeId);
        var summary = services.GetRequiredService<DocumentTreeSummaryService>();
        var fresh = await summary.SummarizeAsync(stale.Nodes, stale.Chunks);
        Assert.True(await store.PublishSummariesAsync(doc.Id, stale.Document.TreeRevision, fresh));
        var after = Assert.IsType<DocumentTreeSnapshot>(await store.GetTreeAsync(doc.Id));
        Assert.NotNull(after.Nodes[0].SummaryText);
        Assert.False(after.Document.SummaryPending);
    }

    [PostgresFact]
    public async Task PostgreSqlTreeMatchesInMemoryScopeAndRejectsForeignTenant()
    {
        var database = $"docmind_tree_{Guid.NewGuid():N}";
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("DOCMIND_TEST_POSTGRES")) { Pooling = false };
        await using var admin = new NpgsqlConnection(settings.ConnectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin))
            await create.ExecuteNonQueryAsync();

        try
        {
            settings.Database = database;
            var options = new DbContextOptionsBuilder<DocMindDbContext>()
                .UseNpgsql(settings.ConnectionString, npgsql => npgsql.UseVector()).Options;
            var tenant = new MutableTenantContext();
            tenant.Set(Guid.NewGuid(), null, "Admin", true);
            await using var db = new DocMindDbContext(options, tenant);
            const string previous = "20261222000200_AddIngestionSecurity";
            const string latest = "20261222000300_AddKnowledgeTree";
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(previous);
            var notebook = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO notebooks ("Id", "TenantId", "Title", "CreatedAtUtc")
                VALUES ({notebook}, {tenant.TenantId}, {"Tree fixture"}, {DateTimeOffset.UtcNow})
                """);
            await migrator.MigrateAsync(latest);
            await migrator.MigrateAsync(previous);
            await migrator.MigrateAsync();
            Assert.True(await db.Notebooks.AnyAsync(row => row.Id == notebook));

            var postgres = new PostgresDocumentStore(db, tenant);
            var memory = new InMemoryDocumentStore(tenant, new InMemoryStoreState());
            var document = await BuildDocumentAsync(tenant.TenantId, notebook);
            await memory.SaveAsync(document);
            await postgres.SaveAsync(document);
            var scope = new RetrievalScope(notebook, null, null, [document.Nodes[1].Id]);
            var vector = document.Chunks[0].Embedding!;
            foreach (var store in new IDocumentStore[] { memory, postgres })
            {
                var hits = await store.HybridSearchAsync("Wednesday", vector, 10, notebookId: notebook,
                    selectedNodeIds: scope.NodeIds);
                Assert.Equal(document.Chunks[0].Id, Assert.Single(hits).ChunkId);
                var treeStore = Assert.IsAssignableFrom<IDocumentTreeStore>(store);
                var expanded = Assert.Single(await treeStore.ExpandContextAsync(hits, scope, 3));
                Assert.Contains("Interview", expanded.Breadcrumb);
                Assert.Empty(await store.HybridSearchAsync("Wednesday", vector, 5, selectedNodeIds: []));
                Assert.Empty(await treeStore.SearchSummariesAsync(vector, scope, 5));
                Assert.NotEmpty(await treeStore.SearchSummariesAsync(vector, scope with { NodeIds = null }, 5));
                await VerifyBroadQueryEvidenceAsync(store, treeStore, tenant, document);
            }

            db.ChangeTracker.Clear();
            var before = Assert.IsType<DocumentTreeSnapshot>(await postgres.GetTreeAsync(document.Id));
            await postgres.UpdateChunkAsync(document.Chunks[0].Id, "The panel meets Thursday.", vector, 10, false);
            var changed = Assert.IsType<DocumentTreeSnapshot>(await postgres.GetTreeAsync(document.Id));
            Assert.True(changed.Document.SummaryPending);
            Assert.Null(changed.Nodes[0].SummaryText);
            Assert.False(await postgres.PublishSummariesAsync(document.Id, before.Document.TreeRevision, before.Nodes));
            Assert.True(await postgres.PublishSummariesAsync(document.Id, changed.Document.TreeRevision, before.Nodes));

            var foreignTenant = new MutableTenantContext();
            foreignTenant.Set(Guid.NewGuid(), null, "Admin", true);
            await using var other = new DocMindDbContext(options, foreignTenant);
            var foreignStore = new PostgresDocumentStore(other, foreignTenant);
            Assert.Null(await foreignStore.GetTreeAsync(document.Id));
            Assert.Empty(await foreignStore.HybridSearchAsync("Wednesday", vector, 5,
                selectedNodeIds: [document.Nodes[1].Id]));
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE {database} WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task BroadQueryUsesRankedLeafEvidenceAndScopedSummaries()
    {
        var tenant = new MutableTenantContext();
        tenant.Set(Guid.NewGuid(), null, "Admin", true);
        var store = new InMemoryDocumentStore(tenant, new InMemoryStoreState());
        var notebook = await store.EnsureDefaultNotebookAsync();
        var document = await BuildDocumentAsync(tenant.TenantId, notebook.Id);
        await store.SaveAsync(document);

        await VerifyBroadQueryEvidenceAsync(store, store, tenant, document);
    }

    private static async Task VerifyBroadQueryEvidenceAsync(IDocumentStore store, IDocumentTreeStore treeStore,
        ITenantContext tenant, KnowledgeDocument document)
    {
        using var chat = new EvidenceClient();
        var service = new RagChatService(new MockEmbeddingGenerator(1536), chat, store, new NoOpReranker(), tenant, PromptBaselineTests.Session(), treeStore);
        var interview = document.Chunks[0];
        var offers = document.Chunks[1];

        async Task<IReadOnlyList<Citation>> AnswerAsync(string query, IReadOnlyList<Guid>? nodes = null)
        {
            var request = new ChatRequest(query, NotebookId: document.NotebookId, TopK: 1,
                DocumentIds: [document.Id], SelectedNodeIds: nodes);
            IReadOnlyList<Citation> citations = [];
            await foreach (var step in service.StreamAnswerAsync(request, "Mock"))
            {
                if (step.Citations is { } found) citations = found;
            }
            return citations;
        }

        var broad = await AnswerAsync(BroadOffersQuery);
        Assert.Equal(offers.Id, broad[0].ChunkId);
        Assert.Contains(broad, hit => hit.ChunkId == interview.Id);
        Assert.Contains(chat.Evidence.EnumerateArray(), item => item.GetProperty("contextExcerpt").GetString() == document.FileName);

        var repeated = await AnswerAsync(BroadInterviewQuery);
        Assert.Equal(interview.Id, repeated[0].ChunkId);
        Assert.Single(repeated, hit => hit.ChunkId == interview.Id);
        Assert.Equal(document.FileName, chat.Evidence[0].GetProperty("contextExcerpt").GetString());

        var scoped = await AnswerAsync(BroadOffersQuery, [offers.NodeId!.Value]);
        Assert.Equal(offers.Id, Assert.Single(scoped).ChunkId);
        Assert.Equal(JsonValueKind.Null, chat.Evidence[0].GetProperty("contextExcerpt").ValueKind);
    }

    private sealed class EvidenceClient : DelegatingChatClient
    {
        public EvidenceClient() : base(new MockChatClient()) { }

        public JsonElement Evidence { get; private set; }

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var input = messages.ToArray();
            const string opening = "<reference_data>\n";
            const string closing = "\n</reference_data>";
            var reference = Assert.Single(input, message => message.Text?.StartsWith(opening, StringComparison.Ordinal) == true).Text!;
            using var json = JsonDocument.Parse(reference[opening.Length..^closing.Length]);
            Evidence = json.RootElement.Clone();
            return base.GetStreamingResponseAsync(input, options, cancellationToken);
        }
    }

    private static async Task<KnowledgeDocument> BuildDocumentAsync(Guid tenant, Guid notebook)
    {
        var document = new KnowledgeDocument
        {
            TenantId = tenant, NotebookId = notebook, FileName = "hiring.md", ContentType = "text/markdown",
            ContentHash = Guid.NewGuid().ToString("N"), Status = DocumentStatus.Indexed, ChunkCount = 2, TreeRevision = 1
        };
        var tree = new DocumentTreeBuilder(document);
        var vector = new float[1536];
        vector[0] = 1;
        using var embedding = new MockEmbeddingGenerator(1536);
        foreach (var title in new[] { "Interview", "Offers" })
        {
            var content = title == "Interview" ? "Interview Wednesday" : "Offers Friday";
            var nodeId = tree.Add(new ParsedSegment(content, null, title), document.Chunks.Count);
            document.Chunks.Add(new DocumentChunk
            {
                DocumentId = document.Id, ChunkIndex = document.Chunks.Count, NodeId = nodeId,
                Content = content, SectionTitle = title,
                Embedding = (await embedding.GenerateVectorAsync(title == "Interview" ? BroadInterviewQuery : BroadOffersQuery)).ToArray()
            });
        }
        document.Nodes.AddRange(tree.Build().Select(node => node with { SummaryText = node.Title, SummaryEmbedding = vector }));
        return document;
    }
}
