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
using DocMind.Infrastructure.Persistence;
using DocMind.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DocMind.IntegrationTests;

public sealed class PublicDemoRbacAndPurgeTests
{
    [PostgresFact]
    public async Task EnforcedAuth_RestrictsReOcrAndChunkEditsToAdmin_WhilePreservingRecruiterUploadAndChat()
    {
        using var root = new EnforcedAuthWebFactory();
        using var admin = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        using var recruiter = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" })).StatusCode);

        var createRes = await admin.PostAsJsonAsync("/api/admin/accounts", new
        {
            label = "Temporary Recruiter",
            email = "recruiter-rbac@example.com",
            password = "Password123!",
            maxDocuments = 5,
            maxRequestsPerDay = 30,
            seedSampleDocs = false
        });
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await recruiter.PostAsJsonAsync("/api/auth/login", new
        {
            email = "recruiter-rbac@example.com",
            password = "Password123!"
        })).StatusCode);

        // Recruiter can still upload and retrieve documents normally
        var notebooks = await recruiter.GetFromJsonAsync<JsonElement[]>("/api/notebooks");
        var notebookId = notebooks![0].GetProperty("id").GetGuid();

        using var form = new MultipartFormDataContent();
        using var fileContent = new ByteArrayContent(Encoding.UTF8.GetBytes("# Public Demo Guide\n\nTemporary demo testers can upload and chat."));
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
        form.Add(fileContent, "file", "demo-guide.md");
        var uploadRes = await recruiter.PostAsync($"/api/documents?notebookId={notebookId}", form);
        Assert.Equal(HttpStatusCode.Accepted, uploadRes.StatusCode);
        var uploadBody = await uploadRes.Content.ReadFromJsonAsync<JsonElement>();
        var docId = uploadBody.GetProperty("id").GetGuid();
        var jobId = uploadBody.GetProperty("jobId").GetGuid();
        await WaitForJobReadyAsync(recruiter, jobId);

        var chunks = await recruiter.GetFromJsonAsync<JsonElement[]>($"/api/documents/{docId}/chunks");
        Assert.NotNull(chunks);
        var chunkId = chunks![0].GetProperty("id").GetGuid();

        // Non-Admin (Recruiter) must be blocked from Admin/Inspector chunk-edit and Re-OCR endpoints
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.GetAsync($"/api/documents/{docId}/ocr-pages")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.PostAsync($"/api/documents/{docId}/pages/1/re-ocr", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.PatchAsJsonAsync($"/api/chunks/{chunkId}", new
        {
            content = "Edited by non-admin",
            markReviewed = true
        })).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.GetAsync($"/api/documents/{docId}/ocr-pages/")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.PostAsync($"/api/documents/{docId}/pages/1/re-ocr/", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await recruiter.GetAsync($"/api/documents/{docId}/tree")).StatusCode);
        using var chat = await recruiter.PostAsJsonAsync("/api/chat/stream",
            new ChatRequest("What can temporary demo testers do?", NotebookId: notebookId));
        Assert.Equal("text/event-stream", chat.Content.Headers.ContentType?.MediaType);
        Assert.Contains("\"type\":\"done\"", await chat.Content.ReadAsStringAsync());
        using var studio = await recruiter.PostAsJsonAsync($"/api/notebooks/{notebookId}/studio",
            new StudioGenerateRequest(StudioArtifactType.Summary));
        studio.EnsureSuccessStatusCode();

        // Upload admin document and confirm Admin still retains chunk-edit & Re-OCR permissions
        using var adminForm = new MultipartFormDataContent();
        using var adminContent = new ByteArrayContent(Encoding.UTF8.GetBytes("# Admin Doc\n\nEditable chunk content."));
        adminContent.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
        adminForm.Add(adminContent, "file", "admin-guide.md");
        var adminUpload = await admin.PostAsync("/api/documents", adminForm);
        Assert.Equal(HttpStatusCode.Accepted, adminUpload.StatusCode);
        var adminBody = await adminUpload.Content.ReadFromJsonAsync<JsonElement>();
        var adminDocId = adminBody.GetProperty("id").GetGuid();
        await WaitForJobReadyAsync(admin, adminBody.GetProperty("jobId").GetGuid());
        var adminChunks = await admin.GetFromJsonAsync<JsonElement[]>($"/api/documents/{adminDocId}/chunks");
        var adminChunkId = adminChunks![0].GetProperty("id").GetGuid();

        using var scope = root.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
        var document = await db.Documents.IgnoreQueryFilters().SingleAsync(d => d.Id == adminDocId);
        var pages = scope.ServiceProvider.GetRequiredService<IOcrPageStorage>();
        using (OcrIngestionScope.Begin(document.Id, document.TenantId, assetAttemptId: document.AssetAttemptId))
            await pages.SavePageImagesAsync(document.Id, 1, [new OcrPageImageData([1], "image/png")]);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/documents/{adminDocId}/pages/1/re-ocr", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/api/documents/{adminDocId}/ocr-pages")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync($"/api/chunks/{adminChunkId}", new
        {
            content = "Updated by admin",
            markReviewed = true
        })).StatusCode);
    }

    [PostgresFact]
    public async Task AdminPurgeAccountDataEndpoint_DeletesAllTenantDataAndObjects_AndBlocksProtectedAccounts()
    {
        using var root = new EnforcedAuthWebFactory();
        using var admin = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        using var tester = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" })).StatusCode);

        var createRes = await admin.PostAsJsonAsync("/api/admin/accounts", new
        {
            label = "Disposable Tester",
            email = "purge-tester@example.com",
            password = "Password123!",
            maxDocuments = 5,
            maxRequestsPerDay = 30,
            seedSampleDocs = false
        });
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var created = await createRes.Content.ReadFromJsonAsync<JsonElement>();
        var accountId = created.GetProperty("id").GetGuid();
        var tenantId = created.GetProperty("tenantId").GetGuid();

        Assert.Equal(HttpStatusCode.OK, (await tester.PostAsJsonAsync("/api/auth/login", new
        {
            email = "purge-tester@example.com",
            password = "Password123!"
        })).StatusCode);

        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes("# Disposable Doc\n\nSensitive uploaded file."));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
        form.Add(content, "file", "secret.md");
        var uploadRes = await tester.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, uploadRes.StatusCode);
        var uploadBody = await uploadRes.Content.ReadFromJsonAsync<JsonElement>();
        var docId = uploadBody.GetProperty("id").GetGuid();
        await WaitForJobReadyAsync(tester, uploadBody.GetProperty("jobId").GetGuid());

        var notebooks = await tester.GetFromJsonAsync<JsonElement[]>("/api/notebooks");
        var notebookId = notebooks![0].GetProperty("id").GetGuid();

        // Create note for the tenant
        Assert.Equal(HttpStatusCode.Created, (await tester.PostAsJsonAsync($"/api/notebooks/{notebookId}/notes", new
        {
            title = "Secret Note",
            content = "Note content"
        })).StatusCode);

        // Admin cannot access purge endpoint anonymously or as Recruiter
        Assert.Equal(HttpStatusCode.Forbidden, (await tester.DeleteAsync($"/api/admin/accounts/{accountId}/data")).StatusCode);

        var sheet = new SpreadsheetSheet
        {
            DocumentId = docId, NotebookId = notebookId, TenantId = tenantId, Name = "Data", ColumnsJson = "[]"
        };
        sheet.Rows.Add(new SpreadsheetRow { TenantId = tenantId, SheetId = sheet.Id, NodeId = Guid.NewGuid(), RowNumber = 1, CellsJson = "[]" });
        var session = new ChatSession { TenantId = tenantId, NotebookId = notebookId, Title = "Private" };
        using (var seed = root.Services.CreateScope())
        {
            var data = seed.ServiceProvider.GetRequiredService<DocMindDbContext>();
            data.AddRange(sheet, session,
                new StoredChatMessage { SessionId = session.Id, TenantId = tenantId, Content = "Private", Role = "user" },
                new StudioArtifact { TenantId = tenantId, NotebookId = notebookId, Title = "Summary", Content = "Private" },
                new EvalRun { TenantId = tenantId, Provider = "Mock", ReportJson = "{}" },
                new OcrCacheEntry { TenantId = tenantId, ImageHash = "ocr", Provider = "Mock", Model = "Mock", MarkdownText = "Private" },
                new EmbeddingCacheEntry { TenantId = tenantId, TextHash = "embedding", Provider = "Mock", Model = "Mock", Dimensions = 1, Embedding = [1] },
                new ObjectDeletionIntent { TenantId = tenantId, DocumentId = Guid.NewGuid() },
                new AccountDailyUsage { TenantId = tenantId, ScopeId = accountId, AccountId = accountId, UtcDay = new DateOnly(2025, 1, 1), ChatCalls = 17 });
            await data.SaveChangesAsync();
            Assert.True(await data.Nodes.IgnoreQueryFilters().AnyAsync(n => n.DocumentId == docId));
        }
        using var anonymous = root.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.DeleteAsync($"/api/admin/accounts/{accountId}/data")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/admin/accounts/{Guid.NewGuid()}/data")).StatusCode);

        // Admin purges temporary user's tenant data
        var purgeRes = await admin.DeleteAsync($"/api/admin/accounts/{accountId}/data");
        Assert.Equal(HttpStatusCode.OK, purgeRes.StatusCode);

        using var scope = root.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
        var objects = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        Assert.Equal(0, await db.Documents.IgnoreQueryFilters().CountAsync(d => d.TenantId == tenantId));
        Assert.Equal(0, await db.Chunks.IgnoreQueryFilters().CountAsync(c => c.DocumentId == docId));
        Assert.Equal(0, await db.Notebooks.IgnoreQueryFilters().CountAsync(n => n.TenantId == tenantId));
        Assert.Equal(0, await db.Notes.IgnoreQueryFilters().CountAsync(n => n.TenantId == tenantId));
        Assert.Empty(await objects.ListKeysAsync($"tenants/{tenantId:N}/"));
        var summary = await purgeRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, summary.GetProperty("deletedDocuments").GetInt32());
        Assert.Equal(1, summary.GetProperty("deletedNotebooks").GetInt32());
        Assert.Equal(1, summary.GetProperty("deletedSessions").GetInt32());
        Assert.False(await db.Nodes.IgnoreQueryFilters().AnyAsync(n => n.TenantId == tenantId));
        Assert.False(await db.Sheets.IgnoreQueryFilters().AnyAsync(n => n.TenantId == tenantId));
        Assert.False(await db.SheetRows.IgnoreQueryFilters().AnyAsync(n => n.SheetId == sheet.Id));
        Assert.False(await db.ChatSessions.IgnoreQueryFilters().AnyAsync(n => n.TenantId == tenantId));
        Assert.False(await db.ChatMessages.IgnoreQueryFilters().AnyAsync(n => n.TenantId == tenantId));
        Assert.False(await db.StudioArtifacts.IgnoreQueryFilters().AnyAsync(n => n.TenantId == tenantId));
        Assert.False(await db.IngestionJobs.IgnoreQueryFilters().AnyAsync(n => n.TenantId == tenantId));
        Assert.False(await db.Set<ObjectDeletionIntent>().IgnoreQueryFilters().AnyAsync(n => n.TenantId == tenantId));
        Assert.False(await db.OcrCacheEntries.IgnoreQueryFilters().AnyAsync(n => n.TenantId == tenantId));
        Assert.False(await db.EmbeddingCacheEntries.IgnoreQueryFilters().AnyAsync(n => n.TenantId == tenantId));
        Assert.False(await db.EvalRuns.IgnoreQueryFilters().AnyAsync(n => n.TenantId == tenantId));
        Assert.True(await db.Set<AccountDailyUsage>().IgnoreQueryFilters().AnyAsync(a => a.AccountId == accountId && a.ChatCalls == 17));
        Assert.False((await db.ProvisionedAccounts.AsNoTracking().SingleAsync(a => a.Id == accountId)).IsRevoked);
        var revoke = await admin.DeleteAsync($"/api/admin/accounts/{accountId}/data?revoke=true");
        revoke.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await tester.GetAsync("/api/auth/me")).StatusCode);

        // Guardrail: Admin or DemoTenantId accounts cannot be purged
        var protectedAccount = new ProvisionedAccount
        {
            Label = "Protected Admin Account",
            Role = AccountRole.Recruiter,
            TenantId = scope.ServiceProvider.GetRequiredService<IOptions<AuthOptions>>().Value.DemoTenantId,
            InviteTokenHash = AuthTokenService.HashToken("tok-protected-" + Guid.NewGuid().ToString("N"))
        };
        db.ProvisionedAccounts.Add(protectedAccount);
        await db.SaveChangesAsync();

        var protectedPurge = await admin.DeleteAsync($"/api/admin/accounts/{protectedAccount.Id}/data");
        Assert.Equal(HttpStatusCode.Conflict, protectedPurge.StatusCode);
        var otherAdmin = new ProvisionedAccount
        {
            Label = "Other admin", Role = AccountRole.Admin, InviteTokenHash = AuthTokenService.HashToken(Guid.NewGuid().ToString())
        };
        db.Add(otherAdmin);
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/admin/accounts/{otherAdmin.Id}/data")).StatusCode);
    }

    [PostgresFact]
    public async Task ExpiredAccountCleanupWorker_PurgesPastGraceAccounts_PreservesInGraceAndProtectedAccounts()
    {
        using var root = new EnforcedAuthWebFactory();
        using var admin = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" })).StatusCode);

        // Provision 2 accounts: one expired beyond 24h grace, one expired only 2h ago (still inside 24h grace)
        var pastGraceRes = await admin.PostAsJsonAsync("/api/admin/accounts", new
        {
            label = "Past Grace User",
            email = "past-grace@example.com",
            password = "Password123!",
            seedSampleDocs = false
        });
        var pastGraceJson = await pastGraceRes.Content.ReadFromJsonAsync<JsonElement>();
        var pastGraceAccountId = pastGraceJson.GetProperty("id").GetGuid();
        var pastGraceTenantId = pastGraceJson.GetProperty("tenantId").GetGuid();

        var inGraceRes = await admin.PostAsJsonAsync("/api/admin/accounts", new
        {
            label = "In Grace User",
            email = "in-grace@example.com",
            password = "Password123!",
            seedSampleDocs = false
        });
        var inGraceJson = await inGraceRes.Content.ReadFromJsonAsync<JsonElement>();
        var inGraceAccountId = inGraceJson.GetProperty("id").GetGuid();
        var inGraceTenantId = inGraceJson.GetProperty("tenantId").GetGuid();

        // Seed data for both tenants before expiring them
        foreach (var (email, fileName) in new[] { ("past-grace@example.com", "old.md"), ("in-grace@example.com", "grace.md") })
        {
            using var client = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/auth/login", new { email, password = "Password123!" })).StatusCode);
            using var form = new MultipartFormDataContent();
            using var file = new ByteArrayContent(Encoding.UTF8.GetBytes($"# {fileName}\n\nWorker cleanup fixture."));
            file.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
            form.Add(file, "file", fileName);
            var up = await client.PostAsync("/api/documents", form);
            Assert.Equal(HttpStatusCode.Accepted, up.StatusCode);
            await WaitForJobReadyAsync(client, (await up.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("jobId").GetGuid());
        }

        // Seed a protected demo-tenant notebook + expired Admin account referencing DemoTenantId
        Guid demoTenantId;
        var now = DateTimeOffset.UtcNow;
        using (var setupScope = root.Services.CreateScope())
        {
            var db = setupScope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            demoTenantId = setupScope.ServiceProvider.GetRequiredService<IOptions<AuthOptions>>().Value.DemoTenantId;

            db.Notebooks.Add(new Notebook { TenantId = demoTenantId, Title = "Protected Admin Notebook" });
            db.ProvisionedAccounts.Add(new ProvisionedAccount
            {
                Label = "Expired Protected Admin",
                Role = AccountRole.Admin,
                TenantId = demoTenantId,
                InviteTokenHash = AuthTokenService.HashToken("tok-adm-" + Guid.NewGuid().ToString("N")),
                ExpiresAtUtc = now.AddDays(-30)
            });
            await db.SaveChangesAsync();

            await db.ProvisionedAccounts.Where(a => a.Id == pastGraceAccountId)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.ExpiresAtUtc, now.AddHours(-30)));
            await db.ProvisionedAccounts.Where(a => a.Id == inGraceAccountId)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.ExpiresAtUtc, now.AddHours(-2)));
        }

        var worker = new ExpiredAccountCleanupWorker(
            root.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new AuthOptions
            {
                DemoTenantId = demoTenantId,
                ExpiredAccountPurgeGraceHours = 24
            }),
            NullLogger<ExpiredAccountCleanupWorker>.Instance);

        var purged = await worker.RunPurgePassAsync(CancellationToken.None);
        Assert.Equal(1, purged);

        // Second pass should be a clean idempotent no-op
        Assert.Equal(0, await worker.RunPurgePassAsync(CancellationToken.None));

        using var verifyScope = root.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<DocMindDbContext>();
        var objects = verifyScope.ServiceProvider.GetRequiredService<IObjectStorage>();

        // Past-grace account data & blobs wiped + revoked
        Assert.Equal(0, await verifyDb.Documents.IgnoreQueryFilters().CountAsync(d => d.TenantId == pastGraceTenantId));
        Assert.Equal(0, await verifyDb.Notebooks.IgnoreQueryFilters().CountAsync(n => n.TenantId == pastGraceTenantId));
        Assert.Empty(await objects.ListKeysAsync($"tenants/{pastGraceTenantId:N}/"));
        var pastAccount = await verifyDb.ProvisionedAccounts.AsNoTracking().SingleAsync(a => a.Id == pastGraceAccountId);
        Assert.True(pastAccount.IsRevoked);

        // In-grace account data & blobs still intact
        Assert.Equal(1, await verifyDb.Documents.IgnoreQueryFilters().CountAsync(d => d.TenantId == inGraceTenantId));
        Assert.NotEmpty(await objects.ListKeysAsync($"tenants/{inGraceTenantId:N}/"));

        // Protected Admin / DemoTenantId untouched
        Assert.True(await verifyDb.Notebooks.IgnoreQueryFilters().AnyAsync(n => n.TenantId == demoTenantId));
    }

    [PostgresFact]
    public async Task Cleanup_RechecksExpirationAfterScan_AndHonorsImmediateGrace()
    {
        using var root = new EnforcedAuthWebFactory();
        using var scope = root.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
        var store = scope.ServiceProvider.GetRequiredService<IAccountLifecycleStore>();
        var now = DateTimeOffset.UtcNow;
        var account = new ProvisionedAccount
        {
            Label = "Renewed", InviteTokenHash = AuthTokenService.HashToken(Guid.NewGuid().ToString()),
            ExpiresAtUtc = now.AddHours(-2)
        };
        var demo = new AuthOptions().DemoTenantId;
        db.Add(account);
        db.Add(new Notebook { TenantId = account.TenantId, Title = "Keep" });
        await db.SaveChangesAsync();
        var cutoff = now.AddHours(-1);
        Assert.Contains(account.Id, await store.ListExpiredRecruiterAccountIdsForPurgeAsync(cutoff, demo));
        account.ExpiresAtUtc = now.AddMinutes(-1);
        await db.SaveChangesAsync();
        Assert.Null(await store.PurgeRecruiterTenantDataAsync(account.Id, demo, true, expiredBeforeUtc: cutoff));
        Assert.True(await db.Notebooks.IgnoreQueryFilters().AnyAsync(n => n.TenantId == account.TenantId));
        var worker = new ExpiredAccountCleanupWorker(root.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new AuthOptions { ExpiredAccountPurgeGraceHours = 0 }),
            NullLogger<ExpiredAccountCleanupWorker>.Instance);
        Assert.Equal(1, await worker.RunPurgePassAsync(default));
        Assert.False(await db.Notebooks.IgnoreQueryFilters().AnyAsync(n => n.TenantId == account.TenantId));
    }

    [PostgresFact]
    public async Task Cleanup_RetriesInterruptedStorageDeletionAfterDatabaseCommit()
    {
        using var root = new EnforcedAuthWebFactory();
        using var scope = root.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
        var store = scope.ServiceProvider.GetRequiredService<IAccountLifecycleStore>();
        var objects = scope.ServiceProvider.GetRequiredService<IObjectStorage>();
        var account = new ProvisionedAccount
        {
            Label = "Interrupted", InviteTokenHash = AuthTokenService.HashToken(Guid.NewGuid().ToString()),
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        db.Add(account);
        await db.SaveChangesAsync();
        var prefix = DocumentObjectKeys.TenantPrefix(account.TenantId);
        await objects.PutAsync(prefix + "pdf-stages/abc/content", new MemoryStream([1]), "application/octet-stream");
        var opts = new AuthOptions { ExpiredAccountPurgeGraceHours = 0 };
        var cutoff = DateTimeOffset.UtcNow;
        await store.PurgeRecruiterTenantDataAsync(account.Id, opts.DemoTenantId, true, expiredBeforeUtc: cutoff);
        Assert.Contains(account.Id, await store.ListExpiredRecruiterAccountIdsForPurgeAsync(cutoff, opts.DemoTenantId));
        var worker = new ExpiredAccountCleanupWorker(root.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(opts), NullLogger<ExpiredAccountCleanupWorker>.Instance);
        Assert.Equal(1, await worker.RunPurgePassAsync(default));
        Assert.Empty(await objects.ListKeysAsync(prefix));
        Assert.Equal(0, await worker.RunPurgePassAsync(default));
    }

    [PostgresFact]
    public async Task DevelopmentHealth_DoesNotAuthorizePublishingATunnel()
    {
        using var root = new EnforcedAuthWebFactory();
        using var client = root.CreateClient();
        var health = await client.GetFromJsonAsync<JsonElement>("/api/health");
        Assert.True(health.TryGetProperty("publicDemoReady", out var ready));
        Assert.False(ready.GetBoolean());
    }

    private static async Task<JsonElement> WaitForJobReadyAsync(HttpClient client, Guid jobId)
    {
        for (var i = 0; i < 60; i++)
        {
            var res = await client.GetAsync($"/api/jobs/{jobId}");
            res.EnsureSuccessStatusCode();
            var body = await res.Content.ReadFromJsonAsync<JsonElement>();
            var status = body.GetProperty("status").GetString();
            Assert.NotEqual("Failed", status);
            if (status == "Ready") return body;
            await Task.Delay(50);
        }
        throw new TimeoutException("Ingestion job did not finish in time.");
    }
}
