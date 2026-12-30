using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Persistence;
using DocMind.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Pgvector;

namespace DocMind.IntegrationTests;

public sealed class Wave3HardeningTests
{
    [PostgresFact]
    public void EfModel_AllTenantScopedEntities_DeclareQueryFilter()
    {
        using var root = new DocMindWebFactory();
        using var scope = root.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();

        // ProvisionedAccount is the tenant directory itself; global tables have no TenantId.
        var globalExemptions = new HashSet<Type> { typeof(ProvisionedAccount) };

        var missingFilters = new List<string>();
        foreach (var entityType in db.Model.GetEntityTypes())
        {
            if (globalExemptions.Contains(entityType.ClrType))
                continue;
            if (entityType.FindProperty("TenantId") is null)
                continue;

            var filters = entityType.GetDeclaredQueryFilters();
            if (filters.Count == 0)
                missingFilters.Add(entityType.ClrType.Name);
        }

        Assert.Empty(missingFilters);
    }

    [PostgresFact]
    public async Task LeafQueryFilters_IsolateChunksAndSpreadsheetRows_AndHnswMatchesCosineOperator()
    {
        using var root = new DocMindWebFactory();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();

        await using (var setupScope = root.Services.CreateAsyncScope())
        {
            var sp = setupScope.ServiceProvider;
            var db = sp.GetRequiredService<DocMindDbContext>();
            var mutable = sp.GetRequiredService<MutableTenantContext>();

            foreach (var (tid, label) in new[] { (tenantA, "Alpha"), (tenantB, "Beta") })
            {
                mutable.Set(tid, null, "Admin", true);
                var store = sp.GetRequiredService<IDocumentStore>();
                var nb = await store.EnsureDefaultNotebookAsync();
                var doc = new KnowledgeDocument
                {
                    TenantId = tid,
                    NotebookId = nb.Id,
                    FileName = $"{label}.xlsx",
                    ContentType = "text/plain",
                    ContentHash = Guid.NewGuid().ToString("N"),
                    Status = DocumentStatus.Indexed,
                    ChunkCount = 1
                };
                var rootNode = DocumentTreeBuilder.CreateRoot(doc);
                doc.Nodes.Add(rootNode);
                var vec = new float[1536];
                vec[0] = tid == tenantA ? 1f : 0.5f;
                doc.Chunks.Add(new DocumentChunk
                {
                    DocumentId = doc.Id,
                    ChunkIndex = 0,
                    NodeId = rootNode.Id,
                    Content = $"{label} secret row",
                    Embedding = vec
                });
                var sheetId = Guid.NewGuid();
                doc.Sheets.Add(new SpreadsheetSheet
                {
                    Id = sheetId,
                    TenantId = tid,
                    NotebookId = nb.Id,
                    DocumentId = doc.Id,
                    Name = "S1",
                    HeaderRow = 1,
                    ColumnsJson = """[{"id":"c1","name":"Val","type":1}]""",
                    Rows =
                    [
                        new SpreadsheetRow
                        {
                            TenantId = tid,
                            SheetId = sheetId,
                            RowNumber = 2,
                            NodeId = rootNode.Id,
                            CellsJson = """[{"text":"10","number":10,"boolean":null}]"""
                        }
                    ]
                });
                await store.SaveAsync(doc);
            }

            // Direct leaf query as Tenant A must NEVER return Tenant B's chunks or sheet rows.
            mutable.Set(tenantA, null, "Admin", true);
            var visibleChunks = await db.Chunks.AsNoTracking().ToListAsync();
            var visibleRows = await db.SheetRows.AsNoTracking().ToListAsync();
            Assert.NotEmpty(visibleChunks);
            Assert.All(visibleChunks, c => Assert.Equal(tenantA, c.TenantId));
            Assert.NotEmpty(visibleRows);
            Assert.All(visibleRows, r => Assert.Equal(tenantA, r.TenantId));

            // Verify HNSW vector_cosine_ops index matches <=> cosine distance operator via EXPLAIN (COSTS OFF).
            await using var tx = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("SET LOCAL enable_seqscan = off;");
            var conn = (NpgsqlConnection)db.Database.GetDbConnection();
            await using var cmd = conn.CreateCommand();
            var queryVec = "[" + string.Join(",", Enumerable.Range(0, 1536).Select(i => i == 0 ? "1" : "0")) + "]";
            cmd.CommandText = $"""
                EXPLAIN (COSTS OFF)
                SELECT "Id" FROM document_chunks
                WHERE "Embedding" IS NOT NULL
                ORDER BY "Embedding" <=> '{queryVec}'::vector(1536)
                LIMIT 5
                """;
            var planLines = new List<string>();
            await using (var reader = await cmd.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                    planLines.Add(reader.GetString(0));
            }
            var plan = string.Join("\n", planLines);
            Assert.Contains("Index Scan", plan, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("IX_document_chunks_Embedding", plan, StringComparison.OrdinalIgnoreCase);
            await tx.RollbackAsync();
        }
    }

    [PostgresFact]
    public async Task Logout_RevokesRecruiterAndAdminSignedTokens_WithoutResettingOnAdminResetOrAdminKeyLogout()
    {
        using var root = new EnforcedAuthWebFactory();
        using var adminClient = root.CreateClient();

        // 1. Recruiter token revocation on logout + immediate re-login validity
        using var createReq = new HttpRequestMessage(HttpMethod.Post, "/api/admin/accounts")
        {
            Content = JsonContent.Create(new
            {
                label = "Logout Test Recruiter",
                email = "logout@example.test",
                password = "Password123!",
                maxNotebooks = 2,
                maxDocuments = 5,
                maxFileSizeBytes = 1024 * 1024,
                maxRequestsPerDay = 20,
                ttlHours = 24,
                seedSampleDocs = false
            })
        };
        createReq.Headers.Add("X-Admin-Key", "test-admin-key");
        var createdRes = await adminClient.SendAsync(createReq);
        Assert.Equal(HttpStatusCode.Created, createdRes.StatusCode);

        var login1 = await adminClient.PostAsJsonAsync("/api/auth/login", new { email = "logout@example.test", password = "Password123!" });
        Assert.Equal(HttpStatusCode.OK, login1.StatusCode);
        var token1 = (await login1.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;

        using (var meReq = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me"))
        {
            meReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token1);
            Assert.Equal(HttpStatusCode.OK, (await adminClient.SendAsync(meReq)).StatusCode);
        }

        using (var logoutReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout"))
        {
            logoutReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token1);
            Assert.Equal(HttpStatusCode.NoContent, (await adminClient.SendAsync(logoutReq)).StatusCode);
        }

        // Old recruiter token MUST be rejected server-side after logout
        using (var staleReq = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me"))
        {
            staleReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token1);
            Assert.Equal(HttpStatusCode.Unauthorized, (await adminClient.SendAsync(staleReq)).StatusCode);
        }

        // Fresh login right after logout MUST succeed (IssuedAtUtc > TokensNotBeforeUtc)
        var login2 = await adminClient.PostAsJsonAsync("/api/auth/login", new { email = "logout@example.test", password = "Password123!" });
        Assert.Equal(HttpStatusCode.OK, login2.StatusCode);
        var token2 = (await login2.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        using (var freshReq = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me"))
        {
            freshReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token2);
            Assert.Equal(HttpStatusCode.OK, (await adminClient.SendAsync(freshReq)).StatusCode);
        }

        // 2. Admin signed session revocation & preservation across settings reset + X-Admin-Key logout safety
        using var adminCookieClient = root.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            HandleCookies = true
        });
        var adminLogin1 = await adminCookieClient.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" });
        Assert.Equal(HttpStatusCode.OK, adminLogin1.StatusCode);
        var adminCookieHeader = adminLogin1.Headers.GetValues("Set-Cookie").First(c => c.StartsWith("docmind_token=", StringComparison.Ordinal));
        var adminToken1 = adminCookieHeader.Split(';')[0]["docmind_token=".Length..];

        // Calling /api/auth/logout with X-Admin-Key must NOT revoke existing signed admin sessions
        using (var keyLogout = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout"))
        {
            keyLogout.Headers.Add("X-Admin-Key", "test-admin-key");
            Assert.Equal(HttpStatusCode.NoContent, (await adminClient.SendAsync(keyLogout)).StatusCode);
        }
        using (var stillValidReq = new HttpRequestMessage(HttpMethod.Get, "/api/admin/settings"))
        {
            stillValidReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken1);
            Assert.Equal(HttpStatusCode.OK, (await adminClient.SendAsync(stillValidReq)).StatusCode);
        }

        // Now logout using the signed admin token -> revokes adminToken1 server-side
        using (var signedAdminLogout = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout"))
        {
            signedAdminLogout.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken1);
            Assert.Equal(HttpStatusCode.NoContent, (await adminClient.SendAsync(signedAdminLogout)).StatusCode);
        }
        using (var revokedAdminReq = new HttpRequestMessage(HttpMethod.Get, "/api/admin/settings"))
        {
            revokedAdminReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken1);
            Assert.Equal(HttpStatusCode.Unauthorized, (await adminClient.SendAsync(revokedAdminReq)).StatusCode);
        }

        // Resetting settings MUST preserve AdminTokensNotBeforeUtc so revoked adminToken1 remains rejected!
        using (var resetReq = new HttpRequestMessage(HttpMethod.Post, "/api/admin/settings/reset"))
        {
            resetReq.Headers.Add("X-Admin-Key", "test-admin-key");
            Assert.Equal(HttpStatusCode.OK, (await adminClient.SendAsync(resetReq)).StatusCode);
        }
        using (var stillRevokedReq = new HttpRequestMessage(HttpMethod.Get, "/api/admin/settings"))
        {
            stillRevokedReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken1);
            Assert.Equal(HttpStatusCode.Unauthorized, (await adminClient.SendAsync(stillRevokedReq)).StatusCode);
        }
    }

    [PostgresFact]
    public async Task CacheLifecycle_ThrottlesTouchAndPrunesExpiredInDemoBypass()
    {
        using var root = new DocMindWebFactory();
        var tenantId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await using (var scope = root.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            var recentTime = now - TimeSpan.FromHours(1);
            var staleTouchTime = now - TimeSpan.FromHours(30);
            var expiredTime = now - TimeSpan.FromDays(45);

            db.EmbeddingCacheEntries.AddRange(
                new EmbeddingCacheEntry
                {
                    TenantId = tenantId, TextHash = "recent-hash", Provider = "Mock", Model = "Mock", Dimensions = 2,
                    Embedding = [1f, 0f], CreatedAtUtc = recentTime, LastAccessedAtUtc = recentTime
                },
                new EmbeddingCacheEntry
                {
                    TenantId = tenantId, TextHash = "stale-touch-hash", Provider = "Mock", Model = "Mock", Dimensions = 2,
                    Embedding = [0f, 1f], CreatedAtUtc = staleTouchTime, LastAccessedAtUtc = staleTouchTime
                },
                new EmbeddingCacheEntry
                {
                    TenantId = tenantId, TextHash = "expired-hash", Provider = "Mock", Model = "Mock", Dimensions = 2,
                    Embedding = [1f, 1f], CreatedAtUtc = expiredTime, LastAccessedAtUtc = expiredTime
                });
            db.OcrCacheEntries.Add(new OcrCacheEntry
            {
                TenantId = tenantId, ImageHash = "old-ocr-hash", Provider = "Mock", Model = "Mock",
                MarkdownText = "old", Confidence = 0.9, CreatedAtUtc = expiredTime
            });
            await db.SaveChangesAsync();

            var embCache = scope.ServiceProvider.GetRequiredService<IEmbeddingCacheStore>();
            var hits = await embCache.GetManyAsync(
                tenantId, ["recent-hash", "stale-touch-hash"], "Mock", "Mock", 2, now - TimeSpan.FromDays(30));
            Assert.Equal(2, hits.Count);

            var recentRow = await db.EmbeddingCacheEntries.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(x => x.TenantId == tenantId && x.TextHash == "recent-hash");
            var staleRow = await db.EmbeddingCacheEntries.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(x => x.TenantId == tenantId && x.TextHash == "stale-touch-hash");

            // Recent (< 24h) row was NOT rewritten; stale (> 24h) row WAS touched.
            Assert.True(Math.Abs((recentRow.LastAccessedAtUtc - recentTime).TotalSeconds) < 2);
            Assert.True(staleRow.LastAccessedAtUtc > now - TimeSpan.FromMinutes(1));
        }

        // DemoBypass worker must still prune expired embedding & OCR cache entries!
        var worker = new ExpiredAccountCleanupWorker(
            root.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new AuthOptions { Mode = "DemoBypass" }),
            NullLogger<ExpiredAccountCleanupWorker>.Instance,
            TimeProvider.System,
            Options.Create(new EmbeddingOptions { CacheTtlDays = 30 }),
            Options.Create(new IngestionOptions { OcrCacheTtlDays = 30 }));
        await worker.RunMaintenancePassAsync(CancellationToken.None);

        await using var verifyScope = root.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<DocMindDbContext>();
        Assert.False(await verifyDb.EmbeddingCacheEntries.IgnoreQueryFilters()
            .AnyAsync(x => x.TenantId == tenantId && x.TextHash == "expired-hash"));
        Assert.False(await verifyDb.OcrCacheEntries.IgnoreQueryFilters()
            .AnyAsync(x => x.TenantId == tenantId && x.ImageHash == "old-ocr-hash"));
        Assert.True(await verifyDb.EmbeddingCacheEntries.IgnoreQueryFilters()
            .AnyAsync(x => x.TenantId == tenantId && x.TextHash == "recent-hash"));
    }

    [PostgresFact]
    public async Task ReindexPending_InPlaceReembedsMismatchedDocs_AndCtxSignatureIsConditional()
    {
        Assert.Equal("OpenAI:text-embedding-3-small:1536",
            EmbeddingSignatureFormatter.Format("OpenAI", "text-embedding-3-small", 1536, contextualPrefix: false));
        Assert.Equal("OpenAI:text-embedding-3-small:1536:ctx",
            EmbeddingSignatureFormatter.Format("OpenAI", "text-embedding-3-small", 1536, contextualPrefix: true));

        using var root = new DocMindWebFactory();
        using var client = root.CreateClient();

        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes("# Reembed Target\n\nImportant quarterly policy update."));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
        form.Add(content, "file", "reembed-target.md");
        var upload = await client.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var uploaded = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var docId = uploaded.GetProperty("id").GetGuid();
        var jobId = uploaded.GetProperty("jobId").GetString()!;
        for (var i = 0; i < 60; i++)
        {
            var job = await client.GetFromJsonAsync<JsonElement>($"/api/jobs/{jobId}");
            if (job.GetProperty("status").GetString() == "Ready") break;
            await Task.Delay(50);
        }

        long revBefore;
        await using (var setupScope = root.Services.CreateAsyncScope())
        {
            var db = setupScope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            var doc = await db.Documents.IgnoreQueryFilters().SingleAsync(d => d.Id == docId);
            revBefore = doc.TreeRevision;
            await db.Documents.IgnoreQueryFilters()
                .Where(d => d.Id == docId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.EmbeddingSignature, "OpenAI:text-embedding-3-small:1536"));
        }

        var reindexRes = await client.PostAsJsonAsync("/api/admin/settings/reindex-pending", new { maxDocuments = 10 });
        Assert.Equal(HttpStatusCode.OK, reindexRes.StatusCode);
        var report = await reindexRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Mock:Mock:1536", report.GetProperty("activeEmbeddingSignature").GetString());
        Assert.Equal(1, report.GetProperty("updatedDocuments").GetInt32());
        Assert.Equal(0, report.GetProperty("remainingPendingCount").GetInt32());

        await using var verifyScope = root.Services.CreateAsyncScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<DocMindDbContext>();
        var updatedDoc = await verifyDb.Documents.IgnoreQueryFilters().SingleAsync(d => d.Id == docId);
        Assert.Equal("Mock:Mock:1536", updatedDoc.EmbeddingSignature);
        Assert.Equal(revBefore + 1, updatedDoc.TreeRevision);
    }

    [PostgresFact]
    public async Task UpdateChunk_ResyncsOcrSpreadsheetRows_AndDropsStaleSheetWhenTableBreaks()
    {
        using var root = new DocMindWebFactory();
        using var scope = root.Services.CreateAsyncScope();
        var ingestion = scope.ServiceProvider.GetRequiredService<DocumentIngestionService>();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();

        var htmlTable = "<table><tr><th>Item</th><th>Price</th></tr><tr><td>Pipe A</td><td>100</td></tr></table>";
        var bytes = Encoding.UTF8.GetBytes(htmlTable);
        var doc = (await ingestion.IngestAsync(new MemoryStream(bytes), "ocr-quote.txt", "text/plain", bytes.Length)).Document;
        var chunk = Assert.Single(await store.ListChunksByDocumentAsync(doc.Id));

        // Update table price from 100 -> 250 -> spreadsheet_rows must reflect 250
        var editedTable = "<table><tr><th>Item</th><th>Price</th></tr><tr><td>Pipe A</td><td>250</td></tr></table>";
        var updated = await ingestion.ReindexChunkAsync(chunk.Id, editedTable, markReviewed: true);
        Assert.NotNull(updated);

        var sheetsAfterEdit = await db.Sheets.AsNoTracking().Include(s => s.Rows)
            .Where(s => s.DocumentId == doc.Id).ToListAsync();
        var sheet = Assert.Single(sheetsAfterEdit);
        var row = Assert.Single(sheet.Rows);
        Assert.Contains("250", row.CellsJson);

        // Break table structure into plain text -> stale OCR sheet must be dropped cleanly
        var broken = await ingestion.ReindexChunkAsync(chunk.Id, "Plain paragraph with no table anymore.", markReviewed: true);
        Assert.NotNull(broken);
        Assert.Empty(await db.Sheets.AsNoTracking().Where(s => s.DocumentId == doc.Id).ToListAsync());
    }

    [PostgresFact]
    public async Task DeleteNotebook_EvictsNotebookAudioCacheAndDeletesScopedAudioObjects()
    {
        using var root = new DocMindWebFactory();
        using var client = root.CreateClient();

        var nb1Res = await client.PostAsJsonAsync("/api/notebooks", new { title = "Audio NB 1" });
        Assert.Equal(HttpStatusCode.Created, nb1Res.StatusCode);
        var nb1Id = (await nb1Res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var nb2Res = await client.PostAsJsonAsync("/api/notebooks", new { title = "Audio NB 2" });
        Assert.Equal(HttpStatusCode.Created, nb2Res.StatusCode);
        var nb2Id = (await nb2Res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var audio1 = Guid.NewGuid();
        var audio2 = Guid.NewGuid();
        var tenantId = root.Services.GetRequiredService<IOptions<AuthOptions>>().Value.DemoTenantId;
        var audioCache = root.Services.GetRequiredService<StudioAudioCache>();
        var objectStorage = root.Services.GetRequiredService<IObjectStorage>();

        audioCache.Set(tenantId, audio1, [1, 2, 3, 4], nb1Id);
        audioCache.Set(tenantId, audio2, [5, 6, 7, 8], nb2Id);
        await using (var s1 = new MemoryStream([1, 2, 3, 4]))
            await objectStorage.PutAsync(DocumentObjectKeys.NotebookAudio(tenantId, nb1Id, audio1), s1, "audio/mpeg");
        await using (var s2 = new MemoryStream([5, 6, 7, 8]))
            await objectStorage.PutAsync(DocumentObjectKeys.NotebookAudio(tenantId, nb2Id, audio2), s2, "audio/mpeg");

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/notebooks/{nb1Id}/audio/{audio1}.mp3")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/notebooks/{nb1Id}")).StatusCode);

        // NB1 audio evicted & deleted from object storage; NB2 audio untouched!
        Assert.Null(audioCache.Get(tenantId, audio1));
        Assert.Null(await objectStorage.GetInfoAsync(DocumentObjectKeys.NotebookAudio(tenantId, nb1Id, audio1)));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/notebooks/{nb1Id}/audio/{audio1}.mp3")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/notebooks/{nb2Id}/audio/{audio2}.mp3")).StatusCode);
    }

    [Fact]
    public async Task UsageTrackingChatClient_SkipsZeroTokenFailedStream()
    {
        var usageStore = new RecordingUsageStore();
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<IAccountUsageStore>(_ => usageStore);
        await using var sp = services.BuildServiceProvider();

        var tenantId = Guid.NewGuid();
        var tracked = new UsageTrackingChatClient(
            new FailingStreamChatClient(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            new HttpContextAccessor(),
            TimeProvider.System);

        using var _ = OcrIngestionScope.Begin(tenantId, null);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var __ in tracked.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")])) { }
        });

        Assert.Equal(0, usageStore.Calls);
    }

    private sealed class FailingStreamChatClient() : DelegatingChatClient(new MockChatClient())
    {
        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            throw new InvalidOperationException("upstream failed before emitting any token");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }

    private sealed class RecordingUsageStore : IAccountUsageStore
    {
        public int Calls { get; private set; }
        public Task RecordUsageAsync(Guid tenantId, Guid? accountId, DateOnly utcDay, AiUsageCategory category,
            long inputTokens, long outputTokens, CancellationToken ct = default)
        {
            Calls++;
            return Task.CompletedTask;
        }
        public Task<IReadOnlyDictionary<Guid, AccountUsageSummary>> GetAccountSummariesAsync(DateOnly utcDay, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyDictionary<Guid, AccountUsageSummary>>(new Dictionary<Guid, AccountUsageSummary>());
    }
}
