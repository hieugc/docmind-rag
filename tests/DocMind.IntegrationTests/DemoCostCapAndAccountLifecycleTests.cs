using System.Collections.Concurrent;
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
using DocMind.Infrastructure.Ocr;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Parsing;
using DocMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace DocMind.IntegrationTests;

public sealed class DemoCostCapAndAccountLifecycleTests
{
    [PostgresFact]
    public async Task EnforcedAuth_RestrictsEvalAndDemoSeedToAdmin_AndForcesNonAdminSoftDelete()
    {
        using var root = new EnforcedAuthWebFactory();
        using var admin = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        using var tester = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" })).StatusCode);

        var createTester = await admin.PostAsJsonAsync("/api/admin/accounts", new
        {
            label = "Demo Tester 1",
            email = "tester1@example.com",
            password = "Password123!",
            maxDocuments = 5,
            maxRequestsPerDay = 30,
            maxOcrPagesPerFile = 20,
            maxOcrPagesPerDay = 100,
            seedSampleDocs = false
        });
        Assert.Equal(HttpStatusCode.Created, createTester.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await tester.PostAsJsonAsync("/api/auth/login", new
        {
            email = "tester1@example.com",
            password = "Password123!"
        })).StatusCode);

        // 1. Tester (non-Admin) must receive 403 on /api/eval/* and /api/demo/seed
        Assert.Equal(HttpStatusCode.Forbidden, (await tester.GetAsync("/api/eval/runs")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await tester.PostAsJsonAsync("/api/eval/run", Array.Empty<EvalQuery>())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await tester.PostAsync("/api/demo/seed", null)).StatusCode);

        // Admin still allowed
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/eval/runs")).StatusCode);

        // 2. Non-Admin DELETE /api/documents/{id} (even without preserveLogs=true) must soft-delete cleanly
        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes("# Tester Doc\n\nSecret note 123."));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
        form.Add(content, "file", "tester-note.md");
        var uploadRes = await tester.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, uploadRes.StatusCode);
        var uploadBody = await uploadRes.Content.ReadFromJsonAsync<JsonElement>();
        var docId = uploadBody.GetProperty("id").GetGuid();
        var jobId = uploadBody.GetProperty("jobId").GetGuid();
        await WaitForJobReadyAsync(tester, jobId);

        // Non-Admin DELETE without ?preserveLogs=true must still soft-delete and keep Admin OCR Inspector logs intact
        var delRes = await tester.DeleteAsync($"/api/documents/{docId}");
        Assert.Equal(HttpStatusCode.NoContent, delRes.StatusCode);

        // Hidden from workspace
        var listed = await tester.GetFromJsonAsync<JsonElement[]>("/api/documents");
        Assert.DoesNotContain(listed!, item => item.GetProperty("id").GetGuid() == docId);

        // Must remain preserved in Admin OCR Inspector logs as workspace-deleted (non-Admin cannot wipe history)
        var inspectorPayload = await admin.GetFromJsonAsync<JsonElement>("/api/admin/ocr-inspector/documents");
        var inspected = Assert.Single(
            inspectorPayload.GetProperty("documents").EnumerateArray(),
            d => d.GetProperty("documentId").GetGuid() == docId);
        Assert.True(inspected.GetProperty("isWorkspaceDeleted").GetBoolean());
    }

    [PostgresFact]
    public async Task TwoWayAccountLifecycle_SupportsDisableReenableAndTtlExtension_PlusUsageTelemetry()
    {
        using var root = new EnforcedAuthWebFactory();
        using var admin = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        using var tester = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" })).StatusCode);

        var createTester = await admin.PostAsJsonAsync("/api/admin/accounts", new
        {
            label = "Lifecycle Tester",
            email = "lifecycle@example.com",
            password = "Password123!",
            maxDocuments = 5,
            maxRequestsPerDay = 30,
            maxOcrPagesPerFile = 20,
            maxOcrPagesPerDay = 100,
            maxTotalOcrPages = 100,
            ttlHours = 24,
            seedSampleDocs = false
        });
        Assert.Equal(HttpStatusCode.Created, createTester.StatusCode);
        var createdJson = await createTester.Content.ReadFromJsonAsync<JsonElement>();
        var accountId = createdJson.GetProperty("id").GetGuid();
        var originalExpires = createdJson.GetProperty("expiresAtUtc").GetDateTimeOffset();

        Assert.Equal(HttpStatusCode.OK, (await tester.PostAsJsonAsync("/api/auth/login", new
        {
            email = "lifecycle@example.com",
            password = "Password123!"
        })).StatusCode);

        // Disable via PATCH
        var disableRes = await admin.PatchAsJsonAsync($"/api/admin/accounts/{accountId}", new { isRevoked = true });
        Assert.Equal(HttpStatusCode.OK, disableRes.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await tester.GetAsync("/api/notebooks")).StatusCode);

        // Re-enable + extend TTL via PATCH
        var enableRes = await admin.PatchAsJsonAsync($"/api/admin/accounts/{accountId}", new
        {
            isRevoked = false,
            extendHours = 48
        });
        Assert.Equal(HttpStatusCode.OK, enableRes.StatusCode);
        var enabledJson = await enableRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(enabledJson.GetProperty("isRevoked").GetBoolean());
        Assert.True(enabledJson.GetProperty("expiresAtUtc").GetDateTimeOffset() >= originalExpires.AddHours(40));

        // Existing cookie / re-login works again cleanly
        Assert.Equal(HttpStatusCode.OK, (await tester.GetAsync("/api/notebooks")).StatusCode);
    }

    [PostgresFact]
    public async Task AccountUpdate_PreservesConcurrentUsageCounters()
    {
        using var testDb = TestPostgresDatabase.Create();
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        await using var sp = services.BuildServiceProvider();

        var store = sp.GetRequiredService<IDocumentStore>();
        var account = new ProvisionedAccount
        {
            Label = "Concurrent Quota User",
            InviteTokenHash = AuthTokenService.HashToken("tok-conc-" + Guid.NewGuid().ToString("N")),
            MaxRequestsPerDay = 25,
            MaxDocuments = 5
        };
        await store.SaveAccountAsync(account);

        var staleSnapshot = await store.GetAccountByIdAsync(account.Id);
        Assert.NotNull(staleSnapshot);

        var consumed = await store.TryConsumeAccountRequestAsync(account.Id);
        Assert.True(consumed.Allowed);

        // Simulate admin updating MaxDocuments with a stale snapshot captured before the concurrent request increment.
        staleSnapshot!.MaxDocuments = 8;
        await store.SaveAccountAsync(staleSnapshot);

        var reloaded = await store.GetAccountByIdAsync(account.Id);
        Assert.NotNull(reloaded);
        Assert.Equal(8, reloaded!.MaxDocuments);
        Assert.Equal(1, reloaded.RequestsUsedToday);
    }

    [PostgresFact]
    public async Task NonAdminDeleteNotebook_PreservesDocumentsAndOcrInspectorLogs_WhileFreeingWorkspaceAndQuota()
    {
        using var root = new EnforcedAuthWebFactory();
        using var admin = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        using var tester = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" })).StatusCode);

        var createTester = await admin.PostAsJsonAsync("/api/admin/accounts", new
        {
            label = "Notebook SoftDelete Tester",
            email = "nbtester@example.com",
            password = "Password123!",
            maxDocuments = 5,
            maxRequestsPerDay = 30,
            seedSampleDocs = false
        });
        Assert.Equal(HttpStatusCode.Created, createTester.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await tester.PostAsJsonAsync("/api/auth/login", new
        {
            email = "nbtester@example.com",
            password = "Password123!"
        })).StatusCode);

        var createNb = await tester.PostAsJsonAsync("/api/notebooks", new { title = "Recruiter Case A" });
        Assert.Equal(HttpStatusCode.Created, createNb.StatusCode);
        var nbId = (await createNb.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes("# Case A\n\nConfidential marker nb-secret-907."));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
        form.Add(content, "file", "case-a.md");
        var uploadRes = await tester.PostAsync($"/api/documents?notebookId={nbId:D}", form);
        Assert.Equal(HttpStatusCode.Accepted, uploadRes.StatusCode);
        var uploadJson = await uploadRes.Content.ReadFromJsonAsync<JsonElement>();
        var docId = uploadJson.GetProperty("id").GetGuid();
        await WaitForJobReadyAsync(tester, uploadJson.GetProperty("jobId").GetGuid());

        // Non-Admin DELETE /api/notebooks/{id} without ?preserveLogs=true
        var delNbRes = await tester.DeleteAsync($"/api/notebooks/{nbId:D}");
        Assert.Equal(HttpStatusCode.NoContent, delNbRes.StatusCode);

        // Notebook vanishes from user's /api/notebooks and documents leave workspace
        var notebooks = await tester.GetFromJsonAsync<JsonElement[]>("/api/notebooks");
        Assert.DoesNotContain(notebooks!, nb => nb.GetProperty("id").GetGuid() == nbId);
        var docs = await tester.GetFromJsonAsync<JsonElement[]>("/api/documents");
        Assert.DoesNotContain(docs!, d => d.GetProperty("id").GetGuid() == docId);

        // Notebook slot is freed cleanly (default MaxNotebooks=3 allows creating another notebook beyond prior count)
        var secondNb = await tester.PostAsJsonAsync("/api/notebooks", new { title = "Replacement Notebook" });
        Assert.Equal(HttpStatusCode.Created, secondNb.StatusCode);

        // Retained in Admin OCR Inspector with readable fallback notebook label and full page/purge inspectability
        var inspectorList = await admin.GetFromJsonAsync<JsonElement>("/api/admin/ocr-inspector/documents");
        var inspected = Assert.Single(
            inspectorList.GetProperty("documents").EnumerateArray(),
            d => d.GetProperty("documentId").GetGuid() == docId);
        Assert.True(inspected.GetProperty("isWorkspaceDeleted").GetBoolean());
        Assert.Equal("Deleted Notebook", inspected.GetProperty("notebookTitle").GetString());

        var pageRes = await admin.GetAsync($"/api/admin/ocr-inspector/documents/{docId:D}/pages/1");
        Assert.Equal(HttpStatusCode.OK, pageRes.StatusCode);

        // Admin Purge must also succeed cleanly even though the parent Notebook row was dismissed
        var purgeRes = await admin.DeleteAsync($"/api/admin/ocr-inspector/documents/{docId:D}");
        Assert.Equal(HttpStatusCode.NoContent, purgeRes.StatusCode);
    }

    [PostgresFact]
    public async Task PatchAccountEndpoint_PreservesConcurrentUsageCounters()
    {
        using var root = new EnforcedAuthWebFactory();
        using var admin = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        using var tester = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" })).StatusCode);

        var createRes = await admin.PostAsJsonAsync("/api/admin/accounts", new
        {
            label = "HTTP Patch Counter Tester",
            email = "patchcounter@example.com",
            password = "Password123!",
            maxDocuments = 5,
            maxRequestsPerDay = 25,
            seedSampleDocs = false
        });
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var accountId = (await createRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.OK, (await tester.PostAsJsonAsync("/api/auth/login", new
        {
            email = "patchcounter@example.com",
            password = "Password123!"
        })).StatusCode);

        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes("# Doc\n\nQuota telemetry content."));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
        form.Add(content, "file", "quota.md");
        var uploadRes = await tester.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, uploadRes.StatusCode);

        var beforeMe = await tester.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal(1, beforeMe.GetProperty("quota").GetProperty("requestsUsedToday").GetInt32());

        var patchRes = await admin.PatchAsJsonAsync($"/api/admin/accounts/{accountId:D}", new
        {
            maxDocuments = 9,
            extendHours = 24
        });
        Assert.Equal(HttpStatusCode.OK, patchRes.StatusCode);

        var afterMe = await tester.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal(9, afterMe.GetProperty("quota").GetProperty("maxDocuments").GetInt32());
        Assert.Equal(1, afterMe.GetProperty("quota").GetProperty("requestsUsedToday").GetInt32());
    }

    [Fact]
    public async Task LayoutDecoupledPdfParser_TruncatesExceedingMaxOcrPagesPerFile_AndChargesOnePhysicalPageAcrossMixedBatches()
    {
        using var testDb = TestPostgresDatabase.Create();
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        services.AddScoped(_ => PromptBaselineTests.Session());
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        services.Configure<AiOptions>(o => { o.Provider = "Gemini"; o.ChatModel = "gemini-3.5-flash-lite"; });
        services.Configure<AuthOptions>(_ => { });
        services.Configure<IngestionOptions>(o =>
        {
            o.MaxOcrPagesPerFile = 2; // PDF has 3 pages -> must truncate to 1..2 without failing!
            o.MaxOcrPagesPerDay = 2;  // Exactly 2 physical pages allowed today!
            o.MaxOcrCallsPerDay = 10; // Multiple task batches per page must not burn daily page budget!
            o.MaxRegionsPerBatch = 6;
            o.RegionCropPaddingPx = 10;
            o.MaxOcrParallelism = 1;
        });

        // Each page has BOTH plain_text and table -> triggers 2 PromptTask batches per page = 4 Vision API calls total for 2 pages!
        var chatCalls = 0;
        var fakeChat = new FuncChatClient(_ =>
        {
            Interlocked.Increment(ref chatCalls);
            return """{"markdown":"Extracted region content","confidence":0.95}""";
        });
        services.AddSingleton<IChatClient>(fakeChat);
        services.AddSingleton<VisionLlmOcrService>();

        await using var sp = services.BuildServiceProvider();
        var ocr = sp.GetRequiredService<VisionLlmOcrService>();
        var renderer = new CountingRenderer();
        var detector = new FixedRegionDetector(_ =>
        [
            new LayoutRegion("plain_text", 10, 10, 180, 70, 0.96),
            new LayoutRegion("table", 10, 80, 180, 170, 0.95)
        ]);

        var parser = new LayoutDecoupledPdfParser(
            detector,
            ocr,
            renderer,
            new ReadyPdfEngine(),
            new NoOpOcrPageStorage(),
            sp.GetRequiredService<IOptions<IngestionOptions>>(),
            aiOptions: sp.GetRequiredService<IOptions<AiOptions>>());

        var tenantId = Guid.NewGuid();
        sp.GetRequiredService<MutableTenantContext>().Set(tenantId, null, "System", true);

        await using var stream = new MemoryStream(CreateMultiPagePdf(3));
        IReadOnlyList<ParsedSegment> segments;
        int? origPages;
        int? indexedPages;
        using (OcrIngestionScope.Begin(Guid.NewGuid(), tenantId, prompts: PromptBaselineTests.Session()))
        {
            segments = await parser.ParseAsync(stream, "long-demo.pdf");
            (origPages, indexedPages) = OcrIngestionScope.GetPageBounds();
        }

        // Only full pages 1..2 rendered and OCR'd; page 3 never rendered!
        Assert.Equal([1, 2], renderer.FullPageRenders.Distinct().OrderBy(p => p).ToArray());
        Assert.Equal(4, segments.Count);
        Assert.All(segments, s => Assert.InRange(s.PageNumber!.Value, 1, 2));
        Assert.Equal(3, origPages);
        Assert.Equal(2, indexedPages);
        Assert.Equal(4, chatCalls); // 2 mixed batches x 2 pages

        // Physical page usage in DB must be 2 (not 4!)
        using var verifyScope = sp.CreateScope();
        verifyScope.ServiceProvider.GetRequiredService<MutableTenantContext>().Set(tenantId, null, "System", true);
        var db = verifyScope.ServiceProvider.GetRequiredService<DocMindDbContext>();
        var pagesUsed = await db.Database
            .SqlQueryRaw<int>("SELECT \"PagesUsed\" AS \"Value\" FROM ocr_daily_usage WHERE \"TenantId\" = {0}", tenantId)
            .SingleAsync();
        Assert.Equal(2, pagesUsed);
    }

    [PostgresFact]
    public async Task PdfUploadAndChat_TruncatedPdfShowsMetadataAndInformsChatOnOmittedPages()
    {
        var seenChatPrompts = new ConcurrentBag<string>();
        var fakeVision = new FuncChatClient(msgs =>
        {
            seenChatPrompts.Add(string.Join("\n", msgs.Select(m => m.Text)));
            return """{"markdown":"Page snippet from indexed window.","confidence":0.94}""";
        });
        using var factory = new DocMindWebFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Ingestion:MaxOcrPagesPerFile", "2");
            builder.UseSetting("Ingestion:MaxOcrPagesPerDay", "20");
            builder.UseSetting("Ingestion:MaxOcrCallsPerDay", "50");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IDocumentParser>();
                services.AddSingleton<IDocumentParser, MarkdownAndTextParser>();
                services.AddSingleton<IPdfPageRenderer>(new CountingRenderer());
                services.AddSingleton<ILayoutDetector>(new FixedRegionDetector(_ =>
                    [new LayoutRegion("plain_text", 10, 10, 180, 70, 0.96)]));
                services.AddSingleton<IDocumentParser>(sp => new LayoutDecoupledPdfParser(
                    sp.GetRequiredService<ILayoutDetector>(),
                    new VisionLlmOcrService(
                        fakeVision,
                        sp.GetRequiredService<IServiceScopeFactory>(),
                        sp.GetRequiredService<IOptions<AiOptions>>(),
                        sp.GetRequiredService<IOptions<AuthOptions>>(),
                        sp.GetRequiredService<IOptions<IngestionOptions>>(),
                        TimeProvider.System),
                    sp.GetRequiredService<IPdfPageRenderer>(),
                    sp.GetRequiredService<PdfEngineReadiness>(),
                    sp.GetRequiredService<IOcrPageStorage>(),
                    sp.GetRequiredService<IOptions<IngestionOptions>>(),
                    aiOptions: sp.GetRequiredService<IOptions<AiOptions>>(),
                    scopeFactory: sp.GetRequiredService<IServiceScopeFactory>()));
            });
        });

        using var api = factory.CreateClient();
        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent(CreateMultiPagePdf(4));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(content, "file", "four-pages-capped.pdf");

        var uploadRes = await api.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, uploadRes.StatusCode);
        var uploadJson = await uploadRes.Content.ReadFromJsonAsync<JsonElement>();
        var docId = uploadJson.GetProperty("id").GetGuid();
        var jobId = uploadJson.GetProperty("jobId").GetGuid();
        var job = await WaitForJobReadyAsync(api, jobId);
        Assert.Equal("Ready", job.GetProperty("status").GetString());

        var docs = await api.GetFromJsonAsync<JsonElement[]>("/api/documents");
        var listed = Assert.Single(docs!, d => d.GetProperty("id").GetGuid() == docId);
        Assert.Equal(4, listed.GetProperty("originalPageCount").GetInt32());
        Assert.Equal(2, listed.GetProperty("indexedPageCount").GetInt32());

        // Chat against the truncated document emits truncatedSources notice on SSE metrics
        var chatRes = await api.PostAsJsonAsync("/api/chat/stream", new ChatRequest("What is on page 4?", DocumentIds: [docId]));
        var streamText = await chatRes.EnsureSuccessStatusCode().Content.ReadAsStringAsync();
        Assert.Contains("\"truncatedSources\"", streamText);
        Assert.Contains("four-pages-capped.pdf", streamText);
        Assert.Contains("\"originalPageCount\":4", streamText);
        Assert.Contains("\"indexedPageCount\":2", streamText);
    }

    [PostgresFact]
    public async Task TesterAccount_EnforcesCumulativeOcrPagesAndTracksUsageAcrossDeleteReupload()
    {
        var fakeVision = new FuncChatClient(_ =>
            """{"markdown":"Account OCR snippet","confidence":0.95}""",
            inputTokens: 120, outputTokens: 35);

        using var factory = new EnforcedAuthWebFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Ingestion:MaxOcrPagesPerFile", "2");
            builder.UseSetting("Ingestion:MaxOcrPagesPerDay", "50");
            builder.UseSetting("Ingestion:MaxOcrCallsPerDay", "50");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IDocumentParser>();
                services.AddSingleton<IDocumentParser, MarkdownAndTextParser>();
                services.AddSingleton<IPdfPageRenderer>(new CountingRenderer());
                services.AddSingleton<ILayoutDetector>(new FixedRegionDetector(_ =>
                    [new LayoutRegion("plain_text", 10, 10, 180, 70, 0.96)]));
                services.AddSingleton<IDocumentParser>(sp => new LayoutDecoupledPdfParser(
                    sp.GetRequiredService<ILayoutDetector>(),
                    new VisionLlmOcrService(
                        fakeVision,
                        sp.GetRequiredService<IServiceScopeFactory>(),
                        sp.GetRequiredService<IOptions<AiOptions>>(),
                        sp.GetRequiredService<IOptions<AuthOptions>>(),
                        sp.GetRequiredService<IOptions<IngestionOptions>>(),
                        TimeProvider.System),
                    sp.GetRequiredService<IPdfPageRenderer>(),
                    sp.GetRequiredService<PdfEngineReadiness>(),
                    sp.GetRequiredService<IOcrPageStorage>(),
                    sp.GetRequiredService<IOptions<IngestionOptions>>(),
                    aiOptions: sp.GetRequiredService<IOptions<AiOptions>>(),
                    scopeFactory: sp.GetRequiredService<IServiceScopeFactory>()));
            });
        });

        using var admin = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        using var tester = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" })).StatusCode);

        var createRes = await admin.PostAsJsonAsync("/api/admin/accounts", new
        {
            label = "Budgeted Tester",
            email = "budget@example.com",
            password = "Password123!",
            maxDocuments = 5,
            maxRequestsPerDay = 30,
            maxOcrPagesPerFile = 2,
            maxOcrPagesPerDay = 10,
            maxTotalOcrPages = 2,
            seedSampleDocs = false
        });
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var accountId = (await createRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.OK, (await tester.PostAsJsonAsync("/api/auth/login", new
        {
            email = "budget@example.com",
            password = "Password123!"
        })).StatusCode);

        // Upload 3-page PDF -> truncated to 2 pages -> consumes 2 total OCR pages
        Guid doc1Id;
        using (var form1 = new MultipartFormDataContent())
        using (var content1 = new ByteArrayContent(CreateMultiPagePdf(3)))
        {
            content1.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form1.Add(content1, "file", "pdf-a.pdf");
            var up1 = await tester.PostAsync("/api/documents", form1);
            Assert.Equal(HttpStatusCode.Accepted, up1.StatusCode);
            var up1Json = await up1.Content.ReadFromJsonAsync<JsonElement>();
            doc1Id = up1Json.GetProperty("id").GetGuid();
            var job1 = await WaitForJobReadyAsync(tester, up1Json.GetProperty("jobId").GetGuid());
            Assert.Equal("Ready", job1.GetProperty("status").GetString());
        }

        // Verify Admin sees cumulative OCR pages + OCR/embedding usage telemetry
        var accounts = await admin.GetFromJsonAsync<JsonElement[]>("/api/admin/accounts");
        var acctRow = Assert.Single(accounts!, a => a.GetProperty("id").GetGuid() == accountId);
        Assert.Equal(2, acctRow.GetProperty("totalOcrPagesUsed").GetInt32());
        Assert.Equal(2, acctRow.GetProperty("maxTotalOcrPages").GetInt32());
        var usage = acctRow.GetProperty("usage");
        Assert.Equal(2, usage.GetProperty("ocrPagesToday").GetInt32());
        Assert.Equal(2, usage.GetProperty("ocrApiCallsToday").GetInt32());
        Assert.Equal(240, usage.GetProperty("ocrInputTokensToday").GetInt64());
        Assert.Equal(70, usage.GetProperty("ocrOutputTokensToday").GetInt64());
        Assert.True(usage.GetProperty("embeddingTokensToday").GetInt64() > 0);

        // Delete pdf-a.pdf to free active workspace slot -> cumulative OCR pages remain 2/2!
        Assert.Equal(HttpStatusCode.NoContent, (await tester.DeleteAsync($"/api/documents/{doc1Id}")).StatusCode);

        // Uploading pdf-b.pdf must be blocked with 429 account_ocr_limit_exceeded!
        using (var form2 = new MultipartFormDataContent())
        using (var content2 = new ByteArrayContent(CreateMultiPagePdf(1)))
        {
            content2.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form2.Add(content2, "file", "pdf-b.pdf");
            var up2 = await tester.PostAsync("/api/documents", form2);
            Assert.Equal(HttpStatusCode.TooManyRequests, up2.StatusCode);
            var up2Body = await up2.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("account_ocr_limit_exceeded", up2Body.GetProperty("code").GetString());
        }

        // Admin raises maxTotalOcrPages -> upload unlocks cleanly
        Assert.Equal(HttpStatusCode.OK, (await admin.PatchAsJsonAsync($"/api/admin/accounts/{accountId}", new { maxTotalOcrPages = 5 })).StatusCode);
        using (var form2Retry = new MultipartFormDataContent())
        using (var content2Retry = new ByteArrayContent(CreateMultiPagePdf(1)))
        {
            content2Retry.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form2Retry.Add(content2Retry, "file", "pdf-b.pdf");
            var up2Retry = await tester.PostAsync("/api/documents", form2Retry);
            Assert.Equal(HttpStatusCode.Accepted, up2Retry.StatusCode);
        }
    }

    [PostgresFact]
    public async Task EnforcedAuth_AdminUploadsBypassDefaultMaxDocumentsLimit()
    {
        using var root = new EnforcedAuthWebFactory().WithWebHostBuilder(b =>
            b.UseSetting("Ingestion:DefaultMaxDocumentsPerAccount", "2"));
        using var admin = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        using var tester = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" })).StatusCode);

        // Admin should upload more than DefaultMaxDocumentsPerAccount (2) without hitting document_limit_exceeded
        for (var i = 0; i < 3; i++)
        {
            using var form = new MultipartFormDataContent();
            using var content = new ByteArrayContent(Encoding.UTF8.GetBytes($"# Admin Doc {i}\n\nBenchmark fixture {i}."));
            content.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
            form.Add(content, "file", $"admin-doc-{i}.md");
            var res = await admin.PostAsync("/api/documents", form);
            Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
        }

        // Tester provisioned with default maxDocuments (inherits 2) still hits 429 on 3rd document
        var createTester = await admin.PostAsJsonAsync("/api/admin/accounts", new
        {
            label = "Capped Tester",
            email = "capped-tester@example.com",
            password = "Password123!",
            seedSampleDocs = false
        });
        Assert.Equal(HttpStatusCode.Created, createTester.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await tester.PostAsJsonAsync("/api/auth/login", new
        {
            email = "capped-tester@example.com",
            password = "Password123!"
        })).StatusCode);

        for (var i = 0; i < 3; i++)
        {
            using var form = new MultipartFormDataContent();
            using var content = new ByteArrayContent(Encoding.UTF8.GetBytes($"# Tester Doc {i}\n\nBody {i}."));
            content.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
            form.Add(content, "file", $"tester-doc-{i}.md");
            var res = await tester.PostAsync("/api/documents", form);
            if (i < 2)
                Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
            else
                Assert.Equal(HttpStatusCode.TooManyRequests, res.StatusCode);
        }
    }

    private static async Task<JsonElement> WaitForJobReadyAsync(HttpClient client, Guid jobId)
    {
        for (var i = 0; i < 60; i++)
        {
            var res = await client.GetAsync($"/api/jobs/{jobId}");
            res.EnsureSuccessStatusCode();
            var body = await res.Content.ReadFromJsonAsync<JsonElement>();
            var status = body.GetProperty("status").GetString();
            if (status is "Ready" or "Failed") return body;
            await Task.Delay(50);
        }
        throw new TimeoutException("Ingestion job did not finish in time.");
    }

    private static byte[] CreateMultiPagePdf(int pageCount)
    {
        using var pdf = new MemoryStream();
        var offsets = new List<long>();
        void Write(string text) => pdf.Write(Encoding.ASCII.GetBytes(text));
        void Object(string text)
        {
            offsets.Add(pdf.Position);
            Write($"{offsets.Count} 0 obj\n{text}\nendobj\n");
        }

        Write("%PDF-1.4\n");
        Object("<< /Type /Catalog /Pages 2 0 R >>");
        var kids = string.Join(' ', Enumerable.Range(0, pageCount).Select(i => $"{3 + i * 2} 0 R"));
        Object($"<< /Type /Pages /Kids [{kids}] /Count {pageCount} >>");
        for (var i = 0; i < pageCount; i++)
        {
            const string content = "q 1 0 0 1 0 0 cm Q\n";
            Object($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents {4 + i * 2} 0 R >>");
            Object($"<< /Length {content.Length} >>\nstream\n{content}endstream");
        }

        var xref = pdf.Position;
        Write($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return pdf.ToArray();
    }

    private sealed class ReadyPdfEngine : PdfEngineReadiness
    {
        public ReadyPdfEngine() : base(null!, null!, Options.Create(new AiOptions())) { }
        public override ValueTask<string?> GetUnavailableReasonAsync(CancellationToken ct = default) => ValueTask.FromResult<string?>(null);
    }

    private sealed class NoOpOcrPageStorage : IOcrPageStorage
    {
        public Task SavePageImagesAsync(Guid documentId, int pageNumber, IReadOnlyList<OcrPageImageData> images, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<OcrPageImageData>> GetPageImagesAsync(Guid documentId, int pageNumber, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<OcrPageImageData>>([]);
        public Task<IReadOnlyList<int>> ListStoredPageNumbersAsync(Guid documentId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<int>>([]);
        public Task DeleteDocumentPagesAsync(Guid documentId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class CountingRenderer : IPdfPageRenderer
    {
        public ConcurrentBag<int> FullPageRenders { get; } = [];

        public Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
            (int X, int Y, int Width, int Height)? crop = null)
            => RenderPageAsync(directory, source, page, ct, crop, scalePxOverride: null);

        public Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
            (int X, int Y, int Width, int Height)? crop, int? scalePxOverride)
        {
            if (scalePxOverride is null) FullPageRenders.Add(page);
            using var bitmap = new SKBitmap(200, 200);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(new SKColor((byte)(page * 50), 80, 140));
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return Task.FromResult(new OcrPageImageData(encoded.ToArray(), "image/png", new DocumentSourceMeta(Page: page)));
        }
    }

    private sealed class FixedRegionDetector(Func<int, IReadOnlyList<LayoutRegion>> byPage) : ILayoutDetector
    {
        private int _calls;
        public string? UnavailableReason => null;
        public Task<IReadOnlyList<LayoutRegion>> DetectAsync(byte[] pagePng, CancellationToken ct = default)
            => Task.FromResult(byPage(Interlocked.Increment(ref _calls)));
    }

    private sealed class FuncChatClient(Func<ChatMessage[], string> respond, long? inputTokens = null, long? outputTokens = null) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var resp = new ChatResponse(new ChatMessage(ChatRole.Assistant, respond(messages.ToArray())));
            if (inputTokens.HasValue || outputTokens.HasValue)
            {
                resp.Usage = new UsageDetails
                {
                    InputTokenCount = inputTokens,
                    OutputTokenCount = outputTokens
                };
            }
            return Task.FromResult(resp);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, (await GetResponseAsync(messages, options, cancellationToken)).Text);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
