using System.Data.Common;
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
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.AI;
using Microsoft.AspNetCore.Hosting;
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

    private static async Task<KnowledgeDocument> ExpansionDocumentAsync(IDocumentStore store, DocumentNodeType type,
        int count, int chars)
    {
        var book = await store.EnsureDefaultNotebookAsync();
        var doc = new KnowledgeDocument { TenantId = book.TenantId, NotebookId = book.Id, FileName = $"{type}.md",
            ContentType = "text/markdown", ContentHash = type.ToString(), Status = DocumentStatus.Indexed, ChunkCount = count };
        var root = DocumentTreeBuilder.CreateRoot(doc);
        var branch = root with { Id = Guid.NewGuid(), ParentId = root.Id, Path = root.Path + ".branch",
            NodeType = type, Depth = 1, OrderIndex = 1 };
        var leaf = branch with { Id = Guid.NewGuid(), ParentId = branch.Id, Path = branch.Path + ".part",
            NodeType = DocumentNodeType.Paragraph, Depth = 2, OrderIndex = 2 };
        doc.Nodes.AddRange([root, branch, leaf]);
        for (int i = 0; i < count; i++)
            doc.Chunks.Add(new DocumentChunk { DocumentId = doc.Id, NodeId = leaf.Id, ChunkIndex = i,
                Content = new string((char)('A' + i % 26), chars) });
        await store.SaveAsync(doc);
        return doc;
    }

    [PostgresFact]
    public async Task ExpansionBoundsProseAndTableWindowsIndependently()
    {
        using var app = new DocMindWebFactory();
        using var scope = app.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var tree = scope.ServiceProvider.GetRequiredService<IDocumentTreeStore>();
        var prose = await ExpansionDocumentAsync(store, DocumentNodeType.Section, 35, 60);
        var table = await ExpansionDocumentAsync(store, DocumentNodeType.Table, 35, 60);
        var result = await tree.ExpandContextAsync(
            [DocumentTreeContext.AsEvidence(prose, prose.Chunks[0]), DocumentTreeContext.AsEvidence(table, table.Chunks[0])],
            new(prose.NotebookId, null, [table.Id, prose.Id], null), 48);
        Assert.Equal(Enumerable.Range(0, 9), result.Where(h => h.DocumentId == prose.Id).Select(h => h.ChunkIndex));
        Assert.Equal(Enumerable.Range(0, 25), result.Where(h => h.DocumentId == table.Id).Select(h => h.ChunkIndex));
    }

    [PostgresFact]
    public async Task ExpansionKeepsContiguousFullTableChunksWithinTokenBudget()
    {
        foreach (var (budget, count) in new[] { (6144, 3), (40000, 8), (1024, 2), (0, 4) })
        {
            using var factory = new DocMindWebFactory();
            using var app = factory.WithWebHostBuilder(b => b.UseSetting("Rag:FullContextMaxTokens", budget.ToString()));
            using var scope = app.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
            var tree = scope.ServiceProvider.GetRequiredService<IDocumentTreeStore>();
            var doc = await ExpansionDocumentAsync(store, DocumentNodeType.Table, 12, 3072);
            var result = await tree.ExpandContextAsync([DocumentTreeContext.AsEvidence(doc, doc.Chunks[1])],
                new(doc.NotebookId, doc.Id, null, null), 48);
            Assert.Equal(doc.Chunks.Take(count).Select(c => c.Content), result.Select(h => h.Content));
        }
    }

    [PostgresFact]
    public async Task PostgreSqlTreeRespectsScopeAndRejectsForeignTenant()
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
            var document = await BuildDocumentAsync(tenant.TenantId, notebook);
            await postgres.SaveAsync(document);
            var scope = new RetrievalScope(notebook, null, null, [document.Nodes[1].Id]);
            var vector = document.Chunks[0].Embedding!;
            var hits = await postgres.HybridSearchAsync("Wednesday", vector, 10, notebookId: notebook,
                selectedNodeIds: scope.NodeIds);
            Assert.Equal(document.Chunks[0].Id, Assert.Single(hits).ChunkId);
            var expanded = Assert.Single(await postgres.ExpandContextAsync(hits, scope, 3));
            Assert.Contains("Interview", expanded.Breadcrumb);
            Assert.Empty(await postgres.HybridSearchAsync("Wednesday", vector, 5, selectedNodeIds: []));
            Assert.Empty(await postgres.SearchSummariesAsync(vector, scope, 5));
            Assert.NotEmpty(await postgres.SearchSummariesAsync(vector, scope with { NodeIds = null }, 5));
            await VerifyBroadQueryEvidenceAsync(postgres, postgres, tenant, document);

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
        using var testDb = TestPostgresDatabase.Create();
        var tenant = new MutableTenantContext();
        tenant.Set(Guid.NewGuid(), null, "Admin", true);
        var options = new DbContextOptionsBuilder<DocMindDbContext>()
            .UseNpgsql(testDb.ConnectionString, npgsql => npgsql.UseVector()).Options;
        await using var db = new DocMindDbContext(options, tenant);
        var store = new PostgresDocumentStore(db, tenant);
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
        Assert.Contains(chat.Evidence, item => item.ContextExcerpt == document.FileName);

        var repeated = await AnswerAsync(BroadInterviewQuery);
        Assert.Equal(interview.Id, repeated[0].ChunkId);
        Assert.Single(repeated, hit => hit.ChunkId == interview.Id);
        Assert.Equal(document.FileName, chat.Evidence[0].ContextExcerpt);

        var scoped = await AnswerAsync(BroadOffersQuery, [offers.NodeId!.Value]);
        Assert.Equal(offers.Id, Assert.Single(scoped).ChunkId);
        Assert.Null(chat.Evidence[0].ContextExcerpt);
    }

    private sealed class EvidenceClient : DelegatingChatClient
    {
        public EvidenceClient() : base(new MockChatClient()) { }

        public IReadOnlyList<ReferenceDataPassage> Evidence { get; private set; } = [];

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var input = messages.ToArray();
            var reference = Assert.Single(input, message => message.Text?.StartsWith("<reference_data>\n", StringComparison.Ordinal) == true).Text!;
            Evidence = ReferenceDataFormat.TryParse(reference) ?? throw new InvalidDataException("Invalid <reference_data> block.");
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

    [PostgresFact]
    public async Task SummaryLease_DeadLettersAfterMaxAttempts_AndSkipsConcurrentClaim()
    {
        using var testDb = TestPostgresDatabase.Create();
        var tenant = new MutableTenantContext();
        tenant.Set(Guid.NewGuid(), null, "Admin", true);
        var options = new DbContextOptionsBuilder<DocMindDbContext>()
            .UseNpgsql(testDb.ConnectionString, npgsql => npgsql.UseVector()).Options;
        await using var db = new DocMindDbContext(options, tenant);
        var store = new PostgresDocumentStore(db, tenant);
        var notebook = await store.EnsureDefaultNotebookAsync();

        var doc = new KnowledgeDocument
        {
            TenantId = tenant.TenantId,
            NotebookId = notebook.Id,
            FileName = "pending-summary.md",
            ContentType = "text/markdown",
            ContentHash = Guid.NewGuid().ToString("N"),
            Status = DocumentStatus.Indexed,
            SummaryPending = true,
            SummaryAttempts = 0
        };
        await store.SaveAsync(doc);

        var claimed1 = await store.ListPendingSummariesAsync();
        Assert.Contains(claimed1, item => item.DocumentId == doc.Id);

        // Concurrent worker cannot claim while lease is held.
        var claimed2 = await store.ListPendingSummariesAsync();
        Assert.DoesNotContain(claimed2, item => item.DocumentId == doc.Id);

        // Simulate 5 failed attempts -> dead-lettered (no longer claimed and SummaryPending cleared).
        await db.Documents.IgnoreQueryFilters()
            .Where(d => d.Id == doc.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.SummaryLeaseId, (Guid?)null)
                .SetProperty(d => d.SummaryLockedUntilUtc, (DateTimeOffset?)null)
                .SetProperty(d => d.SummaryAttempts, 5));

        var claimedAfterDeadLetter = await store.ListPendingSummariesAsync();
        Assert.DoesNotContain(claimedAfterDeadLetter, item => item.DocumentId == doc.Id);
        var pendingAfterDeadLetter = await db.Documents.IgnoreQueryFilters()
            .Where(d => d.Id == doc.Id)
            .Select(d => d.SummaryPending)
            .SingleAsync();
        Assert.False(pendingAfterDeadLetter);
    }

    [PostgresFact]
    public async Task HnswIterativeScan_IsEnabledOnPgvector08_AndRecallsFilteredSubset()
    {
        using var testDb = TestPostgresDatabase.Create();
        var tenant = new MutableTenantContext();
        tenant.Set(Guid.NewGuid(), null, "Admin", true);
        var interceptor = new RecordingHnswCommandInterceptor();
        var options = new DbContextOptionsBuilder<DocMindDbContext>()
            .UseNpgsql(testDb.ConnectionString, npgsql => npgsql.UseVector())
            .AddInterceptors(interceptor)
            .Options;
        await using var db = new DocMindDbContext(options, tenant);
        var store = new PostgresDocumentStore(db, tenant);
        var notebook = await store.EnsureDefaultNotebookAsync();

        var extVersion = await db.Database
            .SqlQueryRaw<string>("SELECT extversion AS \"Value\" FROM pg_extension WHERE extname = 'vector'")
            .SingleAsync();
        var expectIterativeScan = PostgresDocumentStore.IsPgvectorAtLeast08(extVersion);

        var doc = await BuildDocumentAsync(tenant.TenantId, notebook.Id);
        await store.SaveAsync(doc);
        interceptor.Reset();

        var targetNodeId = doc.Nodes[1].Id;
        var hits = await store.HybridSearchAsync("Wednesday", doc.Chunks[0].Embedding!, 5,
            notebookId: notebook.Id, selectedNodeIds: [targetNodeId], vectorOnly: true);

        Assert.Equal(doc.Chunks[0].Id, Assert.Single(hits).ChunkId);
        Assert.Equal(1, interceptor.ExtVersionLookups);
        var setLocal = Assert.Single(interceptor.SetLocalCommands);
        Assert.True(setLocal.HasTransaction, "SET LOCAL must execute inside an active DB transaction.");
        Assert.Contains("SET LOCAL hnsw.ef_search = 100;", setLocal.Sql, StringComparison.Ordinal);
        if (expectIterativeScan)
            Assert.Contains("SET LOCAL hnsw.iterative_scan = relaxed_order;", setLocal.Sql, StringComparison.Ordinal);
        else
            Assert.DoesNotContain("hnsw.iterative_scan", setLocal.Sql, StringComparison.Ordinal);
        Assert.True(interceptor.VectorQueriesInTransaction >= 1);
        Assert.Equal(0, interceptor.VectorQueriesOutsideTransaction);
    }

    [PostgresFact]
    public async Task HnswSession_AppliesSetLocalAndRecoversMissingSourcesInMultiDocHybridSearch()
    {
        using var testDb = TestPostgresDatabase.Create();
        var tenant = new MutableTenantContext();
        tenant.Set(Guid.NewGuid(), null, "Admin", true);
        var interceptor = new RecordingHnswCommandInterceptor();
        var options = new DbContextOptionsBuilder<DocMindDbContext>()
            .UseNpgsql(testDb.ConnectionString, npgsql => npgsql.UseVector())
            .AddInterceptors(interceptor)
            .Options;
        await using var db = new DocMindDbContext(options, tenant);
        var store = new PostgresDocumentStore(db, tenant);
        var notebook = await store.EnsureDefaultNotebookAsync();

        var extVersion = await db.Database
            .SqlQueryRaw<string>("SELECT extversion AS \"Value\" FROM pg_extension WHERE extname = 'vector'")
            .SingleAsync();
        var expectIterativeScan = PostgresDocumentStore.IsPgvectorAtLeast08(extVersion);

        var queryVector = new float[1536];
        queryVector[0] = 1f;

        // Dominant long document (18 chunks > candidateLimit=15 for topK=5) saturates the global top-15 vector window.
        var dominantDoc = BuildVectorDocument(tenant.TenantId, notebook.Id, "dominant-policy.md", chunkCount: 18, queryVector,
            i => $"Dominant corporate handbook clause {i}");

        // Two absent sources with orthogonal/weaker similarity so neither enters the global top-15 candidate window.
        var absentVectorB = new float[1536];
        absentVectorB[0] = 0.25f;
        absentVectorB[1] = 0.968f;
        var absentDocB = BuildVectorDocument(tenant.TenantId, notebook.Id, "absent-annex-b.md", chunkCount: 2, absentVectorB,
            i => $"Warehouse inspection appendix B section {i}");

        var absentVectorC = new float[1536];
        absentVectorC[0] = 0.20f;
        absentVectorC[2] = 0.980f;
        var absentDocC = BuildVectorDocument(tenant.TenantId, notebook.Id, "absent-annex-c.md", chunkCount: 2, absentVectorC,
            i => $"Emergency escalation annex C section {i}");

        await store.SaveAsync(dominantDoc);
        await store.SaveAsync(absentDocB);
        await store.SaveAsync(absentDocC);
        interceptor.Reset();

        // Run full HybridSearch (vectorOnly: false) with topK=5 so the missing-source recovery branch runs on PostgreSQL.
        var hits = await store.HybridSearchAsync("unmatchedtokenxyz", queryVector, topK: 5,
            notebookId: notebook.Id, vectorOnly: false);

        Assert.Contains(hits, h => h.DocumentId == dominantDoc.Id);
        Assert.Contains(hits, h => h.DocumentId == absentDocB.Id);
        Assert.Contains(hits, h => h.DocumentId == absentDocC.Id);

        // First HNSW session serves the primary vector search; second HNSW session serves the missing-source recovery loop.
        Assert.Equal(1, interceptor.ExtVersionLookups);
        Assert.Equal(2, interceptor.SetLocalCommands.Count);
        Assert.All(interceptor.SetLocalCommands, cmd =>
        {
            Assert.True(cmd.HasTransaction, "Every SET LOCAL HNSW command must run inside an active DB transaction.");
            Assert.Contains("SET LOCAL hnsw.ef_search = 100;", cmd.Sql, StringComparison.Ordinal);
            if (expectIterativeScan)
                Assert.Contains("SET LOCAL hnsw.iterative_scan = relaxed_order;", cmd.Sql, StringComparison.Ordinal);
            else
                Assert.DoesNotContain("hnsw.iterative_scan", cmd.Sql, StringComparison.Ordinal);
        });
        // 1 global vector query + 2 per-missing-document recovery vector queries, all inside HNSW transactions.
        Assert.Equal(3, interceptor.VectorQueriesInTransaction);
        Assert.Equal(0, interceptor.VectorQueriesOutsideTransaction);
    }

    private static KnowledgeDocument BuildVectorDocument(
        Guid tenantId,
        Guid notebookId,
        string fileName,
        int chunkCount,
        float[] embedding,
        Func<int, string> contentFactory)
    {
        var doc = new KnowledgeDocument
        {
            TenantId = tenantId,
            NotebookId = notebookId,
            FileName = fileName,
            ContentType = "text/markdown",
            ContentHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{fileName}:{Guid.NewGuid()}"))),
            Status = DocumentStatus.Indexed,
            ChunkCount = chunkCount
        };
        var tree = new DocumentTreeBuilder(doc);
        for (var i = 0; i < chunkCount; i++)
        {
            var text = contentFactory(i);
            var nodeId = tree.Add(new ParsedSegment(text, null, $"Section {i}"), i);
            doc.Chunks.Add(new DocumentChunk
            {
                DocumentId = doc.Id,
                ChunkIndex = i,
                NodeId = nodeId,
                Content = text,
                SectionTitle = $"Section {i}",
                Embedding = embedding.ToArray()
            });
        }
        doc.Nodes.AddRange(tree.Build());
        return doc;
    }

    private sealed class RecordingHnswCommandInterceptor : DbCommandInterceptor
    {
        public List<(string Sql, bool HasTransaction)> SetLocalCommands { get; } = [];
        public int ExtVersionLookups { get; private set; }
        public int VectorQueriesInTransaction { get; private set; }
        public int VectorQueriesOutsideTransaction { get; private set; }

        public void Reset()
        {
            SetLocalCommands.Clear();
            ExtVersionLookups = 0;
            VectorQueriesInTransaction = 0;
            VectorQueriesOutsideTransaction = 0;
        }

        private void Record(DbCommand command)
        {
            var sql = command.CommandText ?? string.Empty;
            var hasTx = command.Transaction is not null;
            if (sql.Contains("SET LOCAL hnsw.", StringComparison.OrdinalIgnoreCase))
                SetLocalCommands.Add((sql, hasTx));
            if (sql.Contains("FROM pg_extension", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("'vector'", StringComparison.OrdinalIgnoreCase))
                ExtVersionLookups++;
            if (sql.Contains("<=>", StringComparison.Ordinal))
            {
                if (hasTx) VectorQueriesInTransaction++;
                else VectorQueriesOutsideTransaction++;
            }
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
