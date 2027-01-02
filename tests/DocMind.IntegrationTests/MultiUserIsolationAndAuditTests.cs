using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Parsing;
using DocMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DocMind.IntegrationTests;

public sealed class MultiUserIsolationAndAuditTests
{
    [PostgresFact]
    public async Task SharedTenant_TwoUsers_StayIsolated_AndPurgingOnePreservesSiblingAndSharedCatalog()
    {
        using var root = new EnforcedAuthWebFactory();
        using var admin = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        using var userA = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        using var userB = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" })).StatusCode);

        var sharedTenantId = Guid.NewGuid();
        var acctARes = await admin.PostAsJsonAsync("/api/admin/accounts", new CreateAccountRequest(
            "User A", MaxNotebooks: 3, MaxDocuments: 5, MaxRequestsPerDay: 50, TtlHours: 24, SeedSampleDocs: false,
            Email: "user-a-shared@example.com", Password: "Password123!", Role: AccountRole.Recruiter, TenantId: sharedTenantId));
        Assert.Equal(HttpStatusCode.Created, acctARes.StatusCode);
        var acctAJson = await acctARes.Content.ReadFromJsonAsync<JsonElement>();
        var acctAId = acctAJson.GetProperty("id").GetGuid();

        var acctBRes = await admin.PostAsJsonAsync("/api/admin/accounts", new CreateAccountRequest(
            "User B", MaxNotebooks: 3, MaxDocuments: 5, MaxRequestsPerDay: 50, TtlHours: 24, SeedSampleDocs: false,
            Email: "user-b-shared@example.com", Password: "Password123!", Role: AccountRole.Recruiter, TenantId: sharedTenantId));
        Assert.Equal(HttpStatusCode.Created, acctBRes.StatusCode);
        var acctBJson = await acctBRes.Content.ReadFromJsonAsync<JsonElement>();
        var acctBId = acctBJson.GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.OK, (await userA.PostAsJsonAsync("/api/auth/login", new { email = "user-a-shared@example.com", password = "Password123!" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await userB.PostAsJsonAsync("/api/auth/login", new { email = "user-b-shared@example.com", password = "Password123!" })).StatusCode);

        // Both users upload identical filename + identical content inside the shared TenantId.
        const string identicalBody = "# Confidential Invoice\n\nSecret line item value 99123 USD.\n";
        var docAId = await UploadMarkdownAndWaitAsync(userA, "invoice.md", identicalBody);
        var docBId = await UploadMarkdownAndWaitAsync(userB, "invoice.md", identicalBody);
        Assert.NotEqual(docAId, docBId);

        // Seed a TenantShared catalog document inside the shared tenant.
        Guid sharedDocId;
        using (var scope = root.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            sp.GetRequiredService<MutableTenantContext>().Set(sharedTenantId, null, "Admin", true, AccessOwnership.SystemOwner, AccessScopeMode.AdminRepair);
            var store = sp.GetRequiredService<IDocumentStore>();
            var sharedNb = new Notebook
            {
                TenantId = sharedTenantId,
                OwnerUserId = AccessOwnership.SystemOwner,
                Visibility = DocumentVisibility.TenantShared,
                Title = "Shared Catalog"
            };
            await store.SaveNotebookAsync(sharedNb);
            var sharedDoc = new KnowledgeDocument
            {
                TenantId = sharedTenantId,
                NotebookId = sharedNb.Id,
                OwnerUserId = AccessOwnership.SystemOwner,
                Visibility = DocumentVisibility.TenantShared,
                CacheOwnerKey = AccessOwnership.SharedCacheOwnerKey,
                FileName = "catalog.md",
                ContentType = "text/markdown",
                ContentHash = AuthTokenService.HashToken("catalog-v1"),
                LogicalDocKey = "catalog.md",
                Status = DocumentStatus.Indexed,
                IsActive = true,
                ChunkCount = 1,
                Chunks = [new DocumentChunk { ChunkIndex = 0, Content = "Shared product SKU-777 price is 42 USD.", TokenEstimate = 10 }]
            };
            await store.SaveAsync(sharedDoc);
            sharedDocId = sharedDoc.Id;
        }

        // User A sees own invoice.md + shared catalog.md, NEVER User B's invoice.md.
        var docsA = await userA.GetFromJsonAsync<JsonElement[]>("/api/documents");
        Assert.Contains(docsA!, d => d.GetProperty("id").GetGuid() == docAId);
        Assert.Contains(docsA!, d => d.GetProperty("id").GetGuid() == sharedDocId);
        Assert.DoesNotContain(docsA!, d => d.GetProperty("id").GetGuid() == docBId);

        // Non-admin User A cannot delete or toggle the TenantShared catalog document.
        Assert.Equal(HttpStatusCode.NotFound, (await userA.DeleteAsync($"/api/documents/{sharedDocId}")).StatusCode);

        // User A cannot delete User B's private document.
        Assert.Equal(HttpStatusCode.NotFound, (await userA.DeleteAsync($"/api/documents/{docBId}")).StatusCode);

        // StudioAudioCache isolates identical AudioId by OwnerUserId inside the shared tenant.
        var audioCache = root.Services.GetRequiredService<StudioAudioCache>();
        var audioId = Guid.NewGuid();
        audioCache.Set(sharedTenantId, acctAId.ToString("D"), audioId, [1, 2, 3]);
        Assert.NotNull(audioCache.Get(sharedTenantId, acctAId.ToString("D"), audioId));
        Assert.Null(audioCache.Get(sharedTenantId, acctBId.ToString("D"), audioId));

        // Stage object prefixes partition identical (TenantId, ContentHash) by SHA-256 hex digest of CacheOwnerKey.
        var sharedHash = AuthTokenService.HashToken("identical-pdf-bytes");
        var stagePrefixA = DocumentObjectKeys.PdfStages(sharedTenantId, sharedHash, acctAId.ToString("D"));
        var stagePrefixB = DocumentObjectKeys.PdfStages(sharedTenantId, sharedHash, acctBId.ToString("D"));
        Assert.NotEqual(stagePrefixA, stagePrefixB);
        Assert.DoesNotContain(acctAId.ToString("D"), stagePrefixA, StringComparison.OrdinalIgnoreCase);

        // Purging User A deletes User A's documents while preserving User B AND TenantShared catalog.
        var purgeRes = await admin.DeleteAsync($"/api/admin/accounts/{acctAId}/data?revoke=true");
        Assert.Equal(HttpStatusCode.OK, purgeRes.StatusCode);

        var docsBAfter = await userB.GetFromJsonAsync<JsonElement[]>("/api/documents");
        Assert.Contains(docsBAfter!, d => d.GetProperty("id").GetGuid() == docBId);
        Assert.Contains(docsBAfter!, d => d.GetProperty("id").GetGuid() == sharedDocId);
    }

    [PostgresFact]
    public async Task HostJwtBearerAuth_AuthenticatesEndUser_AndEnforcesExplicitDocumentsPolicy()
    {
        const string hostSecret = "host-app-jwt-secret-key-minimum-32-bytes!";
        using var root = new EnforcedAuthWebFactory().WithWebHostBuilder(b =>
        {
            b.UseSetting("Auth:TenantSigningKeys:host-portal", hostSecret);
        });
        using var admin = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" })).StatusCode);

        var tenantId = Guid.NewGuid();
        var putTenant = await admin.PutAsJsonAsync($"/api/admin/tenants/{tenantId}", new UpdateTenantPolicyRequest(
            Name: "Embedded Portal",
            DefaultAgentPrompt: "Answer concisely in Vietnamese.",
            RequireExplicitDocuments: true,
            SigningKeyRef: "host-portal"));
        Assert.Equal(HttpStatusCode.OK, putTenant.StatusCode);

        var jwt = AuthTokenService.CreateHostJwtHs256(tenantId, "external-user-42", hostSecret, DateTimeOffset.UtcNow.AddHours(1));
        using var jwtClient = root.CreateClient();
        jwtClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        var docsRes = await jwtClient.GetAsync("/api/documents");
        Assert.Equal(HttpStatusCode.OK, docsRes.StatusCode);

        // Host JWT is never elevated to GlobalAdmin.
        var adminRes = await jwtClient.GetAsync("/api/admin/accounts");
        Assert.Equal(HttpStatusCode.Forbidden, adminRes.StatusCode);

        // Tenant.RequireExplicitDocuments rejects chat requests without documentIds.
        var chatRes = await jwtClient.PostAsJsonAsync("/api/chat/stream", new ChatRequest("Hello what is in my docs?"));
        Assert.Equal(HttpStatusCode.OK, chatRes.StatusCode);
        var sse = await chatRes.Content.ReadAsStringAsync();
        Assert.Contains("Explicit documentIds are required", sse, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task GlobalAdmin_ChunkEdit_RecordsAuditAndCorrection_InvalidatesCache_AndEnforcesIfMatch()
    {
        using var root = new EnforcedAuthWebFactory();
        using var admin = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        using var user = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" })).StatusCode);

        // Provision a named GlobalAdmin account as well as a regular user.
        var namedAdminRes = await admin.PostAsJsonAsync("/api/admin/accounts", new CreateAccountRequest(
            "Named GlobalAdmin", MaxNotebooks: 5, MaxDocuments: 10, MaxRequestsPerDay: 100, TtlHours: 24, SeedSampleDocs: false,
            Email: "global-admin@example.com", Password: "AdminPassword123!", Role: AccountRole.Admin));
        Assert.Equal(HttpStatusCode.Created, namedAdminRes.StatusCode);
        var namedAdminId = (await namedAdminRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var userRes = await admin.PostAsJsonAsync("/api/admin/accounts", new CreateAccountRequest(
            "Target User", MaxNotebooks: 3, MaxDocuments: 5, MaxRequestsPerDay: 50, TtlHours: 24, SeedSampleDocs: false,
            Email: "target-user@example.com", Password: "Password123!", Role: AccountRole.Recruiter));
        Assert.Equal(HttpStatusCode.Created, userRes.StatusCode);
        var userJson = await userRes.Content.ReadFromJsonAsync<JsonElement>();
        var targetTenantId = userJson.GetProperty("tenantId").GetGuid();
        var targetAccountId = userJson.GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.OK, (await user.PostAsJsonAsync("/api/auth/login", new { email = "target-user@example.com", password = "Password123!" })).StatusCode);
        var docId = await UploadMarkdownAndWaitAsync(user, "scan-note.md", "# Scan\n\nMisread amount 1,950,000 VND.\n");

        Guid chunkId;
        string contentHash;
        using (var scope = root.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            var doc = await db.Documents.IgnoreQueryFilters().SingleAsync(d => d.Id == docId);
            contentHash = doc.ContentHash;
            var chunk = await db.Chunks.IgnoreQueryFilters().FirstAsync(c => c.DocumentId == docId);
            chunk.PageNumber = 1;
            chunk.NeedsReview = true;
            chunkId = chunk.Id;
            await db.SaveChangesAsync();

            var cacheStore = scope.ServiceProvider.GetRequiredService<IOcrCacheStore>();
            await cacheStore.SetAsync(new OcrCacheEntry
            {
                TenantId = targetTenantId,
                CacheOwnerKey = targetAccountId.ToString("D"),
                ContentHash = contentHash,
                PageNumber = 1,
                ImageHash = "img-hash-page-1",
                Provider = "OpenAI",
                Model = "gpt-6-luna",
                MarkdownText = "Misread amount 1,950,000 VND.",
                Confidence = 0.95
            });
        }

        using var namedAdmin = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        Assert.Equal(HttpStatusCode.OK, (await namedAdmin.PostAsJsonAsync("/api/auth/login", new { email = "global-admin@example.com", password = "AdminPassword123!" })).StatusCode);

        // Stale If-Match returns 412 Precondition Failed.
        using (var staleReq = new HttpRequestMessage(HttpMethod.Patch, $"/api/admin/ocr-inspector/chunks/{chunkId}")
        {
            Content = JsonContent.Create(new UpdateChunkRequest("Corrected amount 1,850,000 VND.", MarkReviewed: true, ErrorCategory: "digit_strikethrough"))
        })
        {
            staleReq.Headers.TryAddWithoutValidation("If-Match", "\"999\"");
            var staleRes = await namedAdmin.SendAsync(staleReq);
            Assert.Equal(HttpStatusCode.PreconditionFailed, staleRes.StatusCode);
        }

        // Valid If-Match ("0") succeeds, records AdminAuditEvent + OcrCorrection, and invalidates OCR cache.
        using (var validReq = new HttpRequestMessage(HttpMethod.Patch, $"/api/admin/ocr-inspector/chunks/{chunkId}")
        {
            Content = JsonContent.Create(new UpdateChunkRequest("Corrected amount 1,850,000 VND.", MarkReviewed: true, ErrorCategory: "digit_strikethrough", Reason: "Verified against scan"))
        })
        {
            validReq.Headers.TryAddWithoutValidation("If-Match", "\"0\"");
            var okRes = await namedAdmin.SendAsync(validReq);
            Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);
            Assert.Equal("\"1\"", okRes.Headers.ETag?.Tag);
        }

        using (var scope = root.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            var audit = await db.AdminAuditEvents.AsNoTracking().FirstOrDefaultAsync(e => e.DocumentId == docId && e.Action == "admin_edit_chunk");
            Assert.NotNull(audit);
            Assert.Equal(namedAdminId, audit.ActorAccountId);
            Assert.Equal(targetTenantId, audit.TargetTenantId);
            Assert.Equal(targetAccountId.ToString("D"), audit.TargetOwnerUserId);
            Assert.NotNull(audit.BeforeHash);
            Assert.NotNull(audit.AfterHash);
            Assert.NotEqual(audit.BeforeHash, audit.AfterHash);

            var correction = await db.OcrCorrections.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(c => c.ChunkId == chunkId);
            Assert.NotNull(correction);
            Assert.Equal("digit_strikethrough", correction.ErrorCategory);
            Assert.Equal(namedAdminId, correction.ActorAccountId);
            Assert.Contains("1,850,000", correction.CorrectedText);

            var remainingCache = await db.OcrCacheEntries.IgnoreQueryFilters()
                .CountAsync(c => c.TenantId == targetTenantId && c.ContentHash == contentHash && c.PageNumber == 1);
            Assert.Equal(0, remainingCache);
        }
    }

    [PostgresFact]
    public void WorkersDisabled_SkipsHostedWorkers_AndDecouplesApiReadinessFromOnnxAndPoppler()
    {
        using var apiOnly = new DocMindWebFactory().WithWebHostBuilder(b => b.UseSetting("Workers:Enabled", "false"));
        var hostedNames = apiOnly.Services.GetServices<IHostedService>().Select(s => s.GetType().Name).ToArray();
        Assert.DoesNotContain("DurableIngestionWorker", hostedNames);
        Assert.DoesNotContain("DocumentTreeSummaryWorker", hostedNames);
        Assert.DoesNotContain("ExpiredAccountCleanupWorker", hostedNames);
        Assert.DoesNotContain("ExternalSyncWorker", hostedNames);

        var readiness = new PdfEngineReadiness(
            detector: null,
            ocr: new StubLiveOcrService(),
            ai: Options.Create(new AiOptions { Provider = "OpenAI", ApiKey = "sk-test-key" }),
            workersEnabled: false);
        Assert.Null(readiness.GetUnavailableReasonAsync().AsTask().GetAwaiter().GetResult());
    }

    private static async Task<Guid> UploadMarkdownAndWaitAsync(HttpClient client, string fileName, string content)
    {
        using var form = new MultipartFormDataContent();
        using var bytes = new ByteArrayContent(Encoding.UTF8.GetBytes(content));
        bytes.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
        form.Add(bytes, "file", fileName);
        var upload = await client.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var body = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var jobId = body.GetProperty("jobId").GetGuid();
        var docId = body.GetProperty("id").GetGuid();
        for (var i = 0; i < 60; i++)
        {
            var poll = await client.GetFromJsonAsync<JsonElement>($"/api/jobs/{jobId}");
            var status = poll.GetProperty("status").GetString();
            if (status == "Ready") return docId;
            if (status == "Failed") throw new InvalidOperationException("Upload job failed unexpectedly.");
            await Task.Delay(50);
        }
        throw new TimeoutException("Upload job timed out.");
    }

    private sealed class StubLiveOcrService : IOcrService
    {
        public Task<OcrResult> ExtractMarkdownAsync(byte[] imageBytes, string mimeType, string contextHint, CancellationToken ct = default)
            => Task.FromResult(new OcrResult("ok", 0.99));
    }
}
