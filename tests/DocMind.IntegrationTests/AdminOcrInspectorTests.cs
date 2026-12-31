using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Parsing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace DocMind.IntegrationTests;

public sealed class AdminOcrInspectorTests
{
    [PostgresFact]
    public async Task EnforcedMode_EnforcesAdminRole_AndListsCrossTenantDocuments()
    {
        using var root = new EnforcedAuthWebFactory();
        using var client = root.CreateClient();

        // Missing auth -> 401
        var unauth = await client.GetAsync("/api/admin/ocr-inspector/documents");
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        // Provision two distinct Recruiter tenants via Admin key
        var tenantARes = await SendAdminPostAsync(client, "/api/admin/accounts", new
        {
            label = "Inspector Tenant A",
            maxNotebooks = 2,
            maxDocuments = 10,
            maxFileSizeBytes = 1024 * 1024,
            maxRequestsPerDay = 20,
            ttlHours = 24,
            seedSampleDocs = false
        });
        Assert.Equal(HttpStatusCode.Created, tenantARes.StatusCode);
        var accountA = await tenantARes.Content.ReadFromJsonAsync<JsonElement>();
        var tokenA = accountA.GetProperty("inviteToken").GetString()!;
        var tenantA = accountA.GetProperty("tenantId").GetGuid();

        var tenantBRes = await SendAdminPostAsync(client, "/api/admin/accounts", new
        {
            label = "Inspector Tenant B",
            maxNotebooks = 2,
            maxDocuments = 10,
            maxFileSizeBytes = 1024 * 1024,
            maxRequestsPerDay = 20,
            ttlHours = 24,
            seedSampleDocs = false
        });
        Assert.Equal(HttpStatusCode.Created, tenantBRes.StatusCode);
        var accountB = await tenantBRes.Content.ReadFromJsonAsync<JsonElement>();
        var tokenB = accountB.GetProperty("inviteToken").GetString()!;
        var tenantB = accountB.GetProperty("tenantId").GetGuid();

        // Redeem Recruiter A token & verify Recruiter cannot access /api/admin/ocr-inspector/*
        var jwtA = await RedeemTokenAsync(client, tokenA);
        var jwtB = await RedeemTokenAsync(client, tokenB);

        using (var recruiterReq = new HttpRequestMessage(HttpMethod.Get, "/api/admin/ocr-inspector/documents"))
        {
            recruiterReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwtA);
            var forbidden = await client.SendAsync(recruiterReq);
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        }

        // Upload one document in each tenant
        var docA = await UploadTextDocAsync(client, jwtA, "tenant-a-note.md", "# Tenant A\nFirst tenant note.");
        var docB = await UploadTextDocAsync(client, jwtB, "tenant-b-note.md", "# Tenant B\nSecond tenant note.");

        // Admin inspects across tenants
        using var adminReq = new HttpRequestMessage(HttpMethod.Get, "/api/admin/ocr-inspector/documents");
        adminReq.Headers.Add("X-Admin-Key", "test-admin-key");
        var adminRes = await client.SendAsync(adminReq);
        Assert.Equal(HttpStatusCode.OK, adminRes.StatusCode);

        var body = await adminRes.Content.ReadFromJsonAsync<JsonElement>();
        var docs = body.GetProperty("documents").EnumerateArray().ToArray();
        Assert.Contains(docs, d => d.GetProperty("documentId").GetGuid() == docA && d.GetProperty("tenantId").GetGuid() == tenantA);
        Assert.Contains(docs, d => d.GetProperty("documentId").GetGuid() == docB && d.GetProperty("tenantId").GetGuid() == tenantB);

        // Tenant filter narrows results cleanly
        using var filterReq = new HttpRequestMessage(HttpMethod.Get, $"/api/admin/ocr-inspector/documents?tenantId={tenantB:D}");
        filterReq.Headers.Add("X-Admin-Key", "test-admin-key");
        var filterRes = await client.SendAsync(filterReq);
        Assert.Equal(HttpStatusCode.OK, filterRes.StatusCode);
        var filteredDocs = (await filterRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("documents").EnumerateArray().ToArray();
        Assert.Single(filteredDocs);
        Assert.Equal(docB, filteredDocs[0].GetProperty("documentId").GetGuid());
    }

    [PostgresFact]
    public async Task LayoutDecoupledPdf_CapturesPreviewRawDetectionsNoiseAbandonAndReadingOrder()
    {
        var rawRegions = new[]
        {
            new LayoutRegion("abandon", 0, 0, 200, 12, 0.99),
            new LayoutRegion("plain_text", 10, 90, 190, 140, 0.91),
            new LayoutRegion("title", 10, 20, 190, 50, 0.97),
            new LayoutRegion("figure", 10, 150, 190, 190, 0.95)
        };

        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            ReplaceWithLayoutPipeline(services, _ => rawRegions, new StubBatchOcr(failAfterFirstBatch: false));
        }));
        using var client = factory.CreateClient();

        using var form = CreatePdfForm("layout-trace.pdf", CreateSinglePagePdf());
        var upload = await client.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var uploaded = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var docId = uploaded.GetProperty("id").GetGuid();
        var jobId = uploaded.GetProperty("jobId").GetGuid();

        var job = await WaitForJobTerminalAsync(client, jobId);
        Assert.Equal("Ready", job.GetProperty("status").GetString());

        var inspectRes = await client.GetAsync($"/api/admin/ocr-inspector/documents/{docId:D}/pages/1");
        Assert.Equal(HttpStatusCode.OK, inspectRes.StatusCode);
        var payload = await inspectRes.Content.ReadFromJsonAsync<JsonElement>();

        Assert.True(payload.GetProperty("hasPreview").GetBoolean());
        var pageDiag = payload.GetProperty("pageDiagnostics");
        Assert.Equal(4, pageDiag.GetProperty("totalDetected").GetInt32());
        Assert.Equal(1, pageDiag.GetProperty("discardedNoiseCount").GetInt32());
        Assert.Equal(3, pageDiag.GetProperty("keptRegionCount").GetInt32());
        Assert.Equal("Ready", pageDiag.GetProperty("pageOutcome").GetString());

        // Raw detections preserve abandon noise + original ONNX indices alongside sorted reading-order mapping
        var rawDetections = pageDiag.GetProperty("rawDetections").EnumerateArray().ToArray();
        Assert.Equal(4, rawDetections.Length);
        var noise = Assert.Single(rawDetections, r => r.GetProperty("isNoise").GetBoolean());
        Assert.Equal("abandon", noise.GetProperty("regionType").GetString());
        Assert.True(noise.GetProperty("keptOrderIndex").ValueKind == JsonValueKind.Null);

        // Kept regions are sorted by XyCutReadingOrder: title (rawIndex=2) -> orderIndex=0; plain_text (rawIndex=1) -> orderIndex=1
        var kept = pageDiag.GetProperty("regions").EnumerateArray().ToArray();
        Assert.Equal(3, kept.Length);
        Assert.Equal("title", kept[0].GetProperty("regionType").GetString());
        Assert.Equal(0, kept[0].GetProperty("orderIndex").GetInt32());
        Assert.Equal(2, kept[0].GetProperty("rawIndex").GetInt32());
        Assert.Equal("plain_text", kept[1].GetProperty("regionType").GetString());
        Assert.Equal(1, kept[1].GetProperty("orderIndex").GetInt32());
        Assert.Equal(1, kept[1].GetProperty("rawIndex").GetInt32());
        Assert.Equal("figure", kept[2].GetProperty("regionType").GetString());
        Assert.Equal(2, kept[2].GetProperty("orderIndex").GetInt32());

        // Preview image streams authentic PNG bytes with no-store privacy headers
        var previewRes = await client.GetAsync($"/api/admin/ocr-inspector/documents/{docId:D}/pages/1/preview");
        Assert.Equal(HttpStatusCode.OK, previewRes.StatusCode);
        Assert.Equal("image/png", previewRes.Content.Headers.ContentType?.MediaType);
        Assert.True(previewRes.Headers.CacheControl?.NoStore);
        var pngBytes = await previewRes.Content.ReadAsByteArrayAsync();
        Assert.True(pngBytes.Length > 100);

        // Re-OCR via admin inspector succeeds cleanly
        var reOcrRes = await client.PostAsync($"/api/admin/ocr-inspector/documents/{docId:D}/pages/1/re-ocr", null);
        Assert.Equal(HttpStatusCode.OK, reOcrRes.StatusCode);
    }

    [PostgresFact]
    public async Task FailedJob_PreservesDiagnosticPreviewAndBatchError_AndDeleteCleansDiagnostics()
    {
        var rawRegions = new[]
        {
            new LayoutRegion("title", 10, 15, 190, 45, 0.96),
            new LayoutRegion("isolate_formula", 10, 60, 190, 120, 0.91)
        };

        var stubOcr = new StubBatchOcr { FailAfterFirstBatch = true };
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Ingestion:MaxRegionsPerBatch", "1");
            builder.ConfigureTestServices(services =>
                ReplaceWithLayoutPipeline(services, _ => rawRegions, stubOcr));
        });
        using var client = factory.CreateClient();

        using var form = CreatePdfForm("math-fail.pdf", CreateSinglePagePdf());
        var upload = await client.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var uploaded = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var docId = uploaded.GetProperty("id").GetGuid();
        var jobId = uploaded.GetProperty("jobId").GetGuid();

        var job = await WaitForJobTerminalAsync(client, jobId);
        Assert.Equal("Failed", job.GetProperty("status").GetString());
        Assert.NotEqual("Document processing failed.", job.GetProperty("errorMessage").GetString());

        // Failed job diagnostics & preview remain inspectable by Admin
        var inspectRes = await client.GetAsync($"/api/admin/ocr-inspector/documents/{docId:D}/pages/1");
        Assert.Equal(HttpStatusCode.OK, inspectRes.StatusCode);
        var payload = await inspectRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(payload.GetProperty("hasPreview").GetBoolean());

        var pageDiag = payload.GetProperty("pageDiagnostics");
        Assert.Equal("Failed", pageDiag.GetProperty("pageOutcome").GetString());
        var batches = pageDiag.GetProperty("batches").EnumerateArray().ToArray();
        Assert.Equal(2, batches.Length);
        Assert.Equal("Pass", batches[0].GetProperty("outcome").GetString());
        Assert.Equal("Failed", batches[1].GetProperty("outcome").GetString());
        Assert.False(string.IsNullOrWhiteSpace(batches[1].GetProperty("errorMessage").GetString()));

        var previewRes = await client.GetAsync($"/api/admin/ocr-inspector/documents/{docId:D}/pages/1/preview");
        Assert.Equal(HttpStatusCode.OK, previewRes.StatusCode);

        // Admin retries failed document cleanly once OCR recovers
        stubOcr.FailAfterFirstBatch = false;
        var reprocessRes = await client.PostAsync($"/api/admin/ocr-inspector/documents/{docId:D}/reprocess", null);
        Assert.Equal(HttpStatusCode.Accepted, reprocessRes.StatusCode);
        var repJson = await reprocessRes.Content.ReadFromJsonAsync<JsonElement>();
        var v2DocId = repJson.GetProperty("id").GetGuid();
        var v2JobId = repJson.GetProperty("jobId").GetGuid();
        Assert.Equal(2, repJson.GetProperty("version").GetInt32());
        var v2Job = await WaitForJobTerminalAsync(client, v2JobId);
        Assert.Equal("Ready", v2Job.GetProperty("status").GetString());

        var v2Inspect = await client.GetFromJsonAsync<JsonElement>($"/api/admin/ocr-inspector/documents/{v2DocId:D}/pages/1");
        Assert.Equal("Ready", v2Inspect.GetProperty("pageDiagnostics").GetProperty("pageOutcome").GetString());
        var firstChunkId = v2Inspect.GetProperty("chunks").EnumerateArray().First().GetProperty("id").GetGuid();
        var patchChunkRes = await client.PatchAsJsonAsync($"/api/admin/ocr-inspector/chunks/{firstChunkId:D}",
            new { content = "Admin verified chunk text", markReviewed = true });
        Assert.Equal(HttpStatusCode.OK, patchChunkRes.StatusCode);

        // Deleting document cleans up both DB document and diagnostics files
        var deleteRes = await client.DeleteAsync($"/api/documents/{docId:D}");
        Assert.Equal(HttpStatusCode.NoContent, deleteRes.StatusCode);
        var afterDelete = await client.GetAsync($"/api/admin/ocr-inspector/documents/{docId:D}/pages/1");
        Assert.Equal(HttpStatusCode.NotFound, afterDelete.StatusCode);
        await client.DeleteAsync($"/api/documents/{v2DocId:D}");
    }

    [PostgresFact]
    public async Task VisionLlmOcrService_RecordsSafeHttpStatusOnClientResultException()
    {
        var rawRegions = new[] { new LayoutRegion("plain_text", 10, 15, 190, 90, 0.96) };
        using var handler = new FixedHttpStatusHandler(HttpStatusCode.NotFound, "{\"error\":\"secret-upstream-detail\"}");
        using var http = new HttpClient(handler);
        var openAiOptions = new OpenAI.OpenAIClientOptions
        {
            Endpoint = new Uri("https://example.test/v1/"),
            Transport = new System.ClientModel.Primitives.HttpClientPipelineTransport(http),
            RetryPolicy = new System.ClientModel.Primitives.ClientRetryPolicy(0)
        };
        var failingChatClient = Microsoft.Extensions.AI.OpenAIClientExtensions.AsIChatClient(
            new OpenAI.OpenAIClient(new System.ClientModel.ApiKeyCredential("fake-test-key"), openAiOptions)
                .GetChatClient("gpt-6-luna"));

        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Ai:Provider", "OpenAI");
            builder.UseSetting("Ai:ApiKey", "fake-test-key");
            builder.UseSetting("Ai:ChatModel", "gpt-6-luna");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<PdfEngineReadiness>();
                services.RemoveAll<IDocumentParser>();
                services.RemoveAll<ILayoutDetector>();
                services.RemoveAll<IPdfPageRenderer>();
                services.RemoveAll<IOcrService>();

                services.AddSingleton<PdfEngineReadiness, ReadyPdfEngine>();
                services.AddSingleton<ILayoutDetector>(new StubDetector(_ => rawRegions));
                services.AddSingleton<IPdfPageRenderer>(new StubRenderer());
                services.AddSingleton<IOcrService>(sp => ActivatorUtilities.CreateInstance<DocMind.Infrastructure.AI.VisionLlmOcrService>(sp, failingChatClient));
                services.AddSingleton<IDocumentParser, MarkdownAndTextParser>();
                services.AddSingleton<IDocumentParser>(sp => ActivatorUtilities.CreateInstance<LayoutDecoupledPdfParser>(sp));
            });
        });
        using var client = factory.CreateClient();

        using var form = CreatePdfForm("bad-model-404.pdf", CreateSinglePagePdf());
        var upload = await client.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var uploaded = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var docId = uploaded.GetProperty("id").GetGuid();
        var jobId = uploaded.GetProperty("jobId").GetGuid();

        var job = await WaitForJobTerminalAsync(client, jobId);
        Assert.Equal("Failed", job.GetProperty("status").GetString());
        var jobErr = job.GetProperty("errorMessage").GetString() ?? "";
        Assert.Contains("HTTP 404", jobErr, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-upstream-detail", jobErr, StringComparison.Ordinal);

        var inspectRes = await client.GetAsync($"/api/admin/ocr-inspector/documents/{docId:D}/pages/1");
        Assert.Equal(HttpStatusCode.OK, inspectRes.StatusCode);
        var payload = await inspectRes.Content.ReadFromJsonAsync<JsonElement>();
        var batches = payload.GetProperty("pageDiagnostics").GetProperty("batches").EnumerateArray().ToArray();
        Assert.NotEmpty(batches);
        var err = batches[0].GetProperty("errorMessage").GetString() ?? "";
        Assert.Contains("HTTP 404", err, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-upstream-detail", err, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task VisionLlmOcrService_RecordsSafeUnreachableMessage_WhenProviderConnectionFails()
    {
        var rawRegions = new[] { new LayoutRegion("plain_text", 10, 15, 190, 90, 0.96) };
        using var handler = new ThrowingHttpHandler(() => new HttpRequestException("Connection refused (127.0.0.1:11434)"));
        using var http = new HttpClient(handler);
        var openAiOptions = new OpenAI.OpenAIClientOptions
        {
            Endpoint = new Uri("https://example.test/v1/"),
            Transport = new System.ClientModel.Primitives.HttpClientPipelineTransport(http),
            RetryPolicy = new System.ClientModel.Primitives.ClientRetryPolicy(0)
        };
        var failingChatClient = Microsoft.Extensions.AI.OpenAIClientExtensions.AsIChatClient(
            new OpenAI.OpenAIClient(new System.ClientModel.ApiKeyCredential("fake-test-key"), openAiOptions)
                .GetChatClient("docmind-benchmark-vision:latest"));

        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Ai:Provider", "Ollama");
            builder.UseSetting("Ai:ApiKey", "ollama");
            builder.UseSetting("Ai:ChatModel", "docmind-benchmark-vision:latest");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<PdfEngineReadiness>();
                services.RemoveAll<IDocumentParser>();
                services.RemoveAll<ILayoutDetector>();
                services.RemoveAll<IPdfPageRenderer>();
                services.RemoveAll<IOcrService>();

                services.AddSingleton<PdfEngineReadiness, ReadyPdfEngine>();
                services.AddSingleton<ILayoutDetector>(new StubDetector(_ => rawRegions));
                services.AddSingleton<IPdfPageRenderer>(new StubRenderer());
                services.AddSingleton<IOcrService>(sp => ActivatorUtilities.CreateInstance<DocMind.Infrastructure.AI.VisionLlmOcrService>(sp, failingChatClient));
                services.AddSingleton<IDocumentParser, MarkdownAndTextParser>();
                services.AddSingleton<IDocumentParser>(sp => ActivatorUtilities.CreateInstance<LayoutDecoupledPdfParser>(sp));
            });
        });
        using var client = factory.CreateClient();

        using var form = CreatePdfForm("ollama-down.pdf", CreateSinglePagePdf());
        var upload = await client.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var uploaded = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var jobId = uploaded.GetProperty("jobId").GetGuid();

        var job = await WaitForJobTerminalAsync(client, jobId);
        Assert.Equal("Failed", job.GetProperty("status").GetString());
        var jobErr = job.GetProperty("errorMessage").GetString() ?? "";
        Assert.Contains("unreachable", jobErr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("11434", jobErr, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task AdminSettings_TestAiEndpoint_ReportsChatEmbeddingAndReadinessState()
    {
        using var root = new EnforcedAuthWebFactory();
        using var client = root.CreateClient();

        var unauth = await client.PostAsync("/api/admin/settings/test-ai", null);
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        var acctRes = await SendAdminPostAsync(client, "/api/admin/accounts", new
        {
            label = "Test AI Guard",
            maxNotebooks = 1,
            maxDocuments = 5,
            maxFileSizeBytes = 1024 * 1024,
            maxRequestsPerDay = 10,
            ttlHours = 24,
            seedSampleDocs = false
        });
        Assert.Equal(HttpStatusCode.Created, acctRes.StatusCode);
        var invite = (await acctRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("inviteToken").GetString()!;
        var jwt = await RedeemTokenAsync(client, invite);

        using (var forbiddenReq = new HttpRequestMessage(HttpMethod.Post, "/api/admin/settings/test-ai"))
        {
            forbiddenReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(forbiddenReq)).StatusCode);
        }

        using var adminReq = new HttpRequestMessage(HttpMethod.Post, "/api/admin/settings/test-ai");
        adminReq.Headers.Add("X-Admin-Key", "test-admin-key");
        var res = await client.SendAsync(adminReq);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(body.TryGetProperty("pdfEngine", out var pdfEngine));
        Assert.True(pdfEngine.TryGetProperty("ready", out _));
        Assert.True(body.TryGetProperty("chat", out var chat));
        Assert.Equal("Mock", chat.GetProperty("provider").GetString());
        Assert.True(body.TryGetProperty("embedding", out var embedding));
        Assert.Equal(1536, embedding.GetProperty("dimensions").GetInt32());
    }

    [PostgresFact]
    public async Task SplitHeading_IdentifierRetainsItsOwnBoxAfterIndexAndPageReOcr()
    {
        var ocr = new ConfigurableBatchOcr(i => i switch
        {
            0 => "Application for a registration number",
            1 => "OMB No. 1545-0003",
            _ => "## Tổng giá gói thầu hiệu lực: 1.620.000.000 VND"
        }, 0.96);
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            ReplaceWithLayoutPipeline(services, _ =>
            [
                new LayoutRegion("plain_text", 10, 20, 140, 50),
                new LayoutRegion("plain_text", 140, 20, 190, 50),
                new LayoutRegion("plain_text", 20, 100, 180, 150)
            ], ocr)));
        using var client = factory.CreateClient();
        using var form = CreatePdfForm("split-header.pdf", CreateSinglePagePdf());
        using var upload = await client.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var doc = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var id = doc.GetProperty("id").GetGuid();
        var job = await WaitForJobTerminalAsync(client, doc.GetProperty("jobId").GetGuid());
        Assert.Equal("Ready", job.GetProperty("status").GetString());

        async Task CheckSourceAsync()
        {
            var chunks = await client.GetFromJsonAsync<JsonElement[]>($"/api/documents/{id:D}/chunks");
            var code = Assert.Single(chunks!, c => c.GetProperty("content").GetString()!.Contains("1545-0003"));
            Assert.Equal(1, code.GetProperty("pageNumber").GetInt32());
            var bbox = code.GetProperty("sourceMeta").GetProperty("bbox");
            Assert.Equal(280, bbox[0].GetDouble(), precision: 5);
            Assert.Equal(380, bbox[2].GetDouble(), precision: 5);
            var price = Assert.Single(chunks!, c => c.GetProperty("content").GetString()!.Contains("1.620.000.000"));
            var priceBox = price.GetProperty("sourceMeta").GetProperty("bbox");
            Assert.Equal(40, priceBox[0].GetDouble(), precision: 5);
            Assert.Equal(100, priceBox[1].GetDouble(), precision: 5);
        }

        await CheckSourceAsync();
        using var reOcr = await client.PostAsync($"/api/admin/ocr-inspector/documents/{id:D}/pages/1/re-ocr", null);
        Assert.Equal(HttpStatusCode.OK, reOcr.StatusCode);
        await CheckSourceAsync();
    }

    [PostgresFact]
    public async Task SupersededAmount_InspectorKeepsRawDigitsWhileIndexedChunksRequestReviewEvenAfterReOcr()
    {
        var text = "~~1.950.000.000 VND~~ SUPERSEDED";
        var ocr = new ConfigurableBatchOcr(_ => text, confidence: 0.95);
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            ReplaceWithLayoutPipeline(services, _ => [new LayoutRegion("figure", 10, 20, 180, 100)], ocr)));
        using var client = factory.CreateClient();
        using var form = CreatePdfForm("history.pdf", CreateSinglePagePdf());
        var upload = await client.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var doc = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var docId = doc.GetProperty("id").GetGuid();
        var job = await WaitForJobTerminalAsync(client, doc.GetProperty("jobId").GetGuid());
        Assert.Equal("Ready", job.GetProperty("status").GetString());
        Assert.Contains(job.GetProperty("reviewPages").EnumerateArray(), p => p.GetInt32() == 1);
        var uri = $"/api/admin/ocr-inspector/documents/{docId:D}/pages/1";

        async Task CheckAsync(string uncertain)
        {
            var page = await client.GetFromJsonAsync<JsonElement>(uri);
            var region = Assert.Single(page.GetProperty("pageDiagnostics").GetProperty("regions").EnumerateArray());
            Assert.True(region.GetProperty("needsReview").GetBoolean());
            Assert.Equal("UnverifiedSupersededAmount", region.GetProperty("validationWarning").GetString());
            Assert.Contains(uncertain, region.GetProperty("markdownText").GetString());
            var chunks = await client.GetFromJsonAsync<JsonElement[]>($"/api/documents/{docId:D}/chunks");
            var chunk = Assert.Single(chunks!);
            Assert.True(chunk.GetProperty("needsReview").GetBoolean());
            Assert.DoesNotContain(uncertain, chunk.GetProperty("content").GetString());
            Assert.Contains("cần xác minh", chunk.GetProperty("content").GetString());
        }

        await CheckAsync("1.950");
        text = "ĐÃ HỦY BỎ 1.850.000.000 VND";
        var reOcr = await client.PostAsync(uri + "/re-ocr", null);
        Assert.Equal(HttpStatusCode.OK, reOcr.StatusCode);
        await CheckAsync("1.850");
    }

    [PostgresFact]
    public async Task AdminReOcrPage_HandlesMoreThan16Regions_UpdatesDiagnostics_ConsolidatesShortProse_AndMapsProviderErrorsWithout500()
    {
        var rawRegions = Enumerable.Range(0, 20)
            .Select(i => new LayoutRegion("plain_text", 10, 8 + i * 8, 190, 14 + i * 8, 0.95))
            .ToArray();
        var ocr = new ConfigurableBatchOcr(initialText: i => $"Initial prose fragment {i + 1}");

        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Ingestion:MaxRegionsPerBatch", "6");
            builder.UseSetting("Ingestion:MaxOcrParallelism", "1");
            builder.ConfigureTestServices(services => ReplaceWithLayoutPipeline(services, _ => rawRegions, ocr));
        });
        using var client = factory.CreateClient();

        using var form = CreatePdfForm("reocr-20-regions.pdf", CreateSinglePagePdf());
        var upload = await client.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var uploaded = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var docId = uploaded.GetProperty("id").GetGuid();
        var job = await WaitForJobTerminalAsync(client, uploaded.GetProperty("jobId").GetGuid());
        Assert.Equal("Ready", job.GetProperty("status").GetString());

        ocr.BatchSizes.Clear();
        ocr.Mode = ConfigurableBatchOcr.Behavior.ReOcrPass;
        var reOcrRes = await client.PostAsync($"/api/admin/ocr-inspector/documents/{docId:D}/pages/1/re-ocr", null);
        Assert.Equal(HttpStatusCode.OK, reOcrRes.StatusCode);

        var reOcrJson = await reOcrRes.Content.ReadFromJsonAsync<JsonElement>();
        var updatedChunks = reOcrJson.GetProperty("chunks").EnumerateArray().ToArray();
        Assert.InRange(updatedChunks.Length, 1, 8);
        Assert.Contains(updatedChunks, c => (c.GetProperty("content").GetString() ?? "").Contains("Clean Re-OCR line 1", StringComparison.Ordinal));
        Assert.DoesNotContain(updatedChunks, c => (c.GetProperty("content").GetString() ?? "").Trim() == "..");
        Assert.Equal([6, 6, 6, 2], ocr.BatchSizes.ToArray());

        var inspectRes = await client.GetAsync($"/api/admin/ocr-inspector/documents/{docId:D}/pages/1");
        Assert.Equal(HttpStatusCode.OK, inspectRes.StatusCode);
        var inspectJson = await inspectRes.Content.ReadFromJsonAsync<JsonElement>();
        var regions = inspectJson.GetProperty("pageDiagnostics").GetProperty("regions").EnumerateArray().ToArray();
        Assert.Equal(20, regions.Length);
        Assert.Contains("Clean Re-OCR line 1", regions[0].GetProperty("markdownText").GetString() ?? "");
        Assert.False(regions[0].GetProperty("cacheHit").GetBoolean());

        // Timeout maps cleanly to 504 on both Admin and Workspace re-ocr endpoints (never 500)
        ocr.Mode = ConfigurableBatchOcr.Behavior.ThrowTimeout;
        var adminTimeout = await client.PostAsync($"/api/admin/ocr-inspector/documents/{docId:D}/pages/1/re-ocr", null);
        Assert.Equal(HttpStatusCode.GatewayTimeout, adminTimeout.StatusCode);
        var userTimeout = await client.PostAsync($"/api/documents/{docId:D}/pages/1/re-ocr", null);
        Assert.Equal(HttpStatusCode.GatewayTimeout, userTimeout.StatusCode);

        // Upstream 429 ClientResultException maps cleanly to 429 TooManyRequests
        ocr.Mode = ConfigurableBatchOcr.Behavior.ThrowRateLimit;
        var admin429 = await client.PostAsync($"/api/admin/ocr-inspector/documents/{docId:D}/pages/1/re-ocr", null);
        Assert.Equal(HttpStatusCode.TooManyRequests, admin429.StatusCode);
    }

    private sealed class ConfigurableBatchOcr(Func<int, string> initialText, double confidence = 0.72) : IOcrService, IPageOcrService
    {
        public enum Behavior { Initial, ReOcrPass, ThrowTimeout, ThrowRateLimit }
        public Behavior Mode { get; set; } = Behavior.Initial;
        public List<int> BatchSizes { get; } = [];

        public Task<OcrResult> ExtractMarkdownAsync(byte[] imageBytes, string mimeType, string contextHint, CancellationToken ct = default)
            => Task.FromResult(new OcrResult("Fallback single", 0.94));

        public Task<IReadOnlyList<OcrResult>> ExtractPageAsync(IReadOnlyList<OcrPageImageData> images, string contextHint, bool bypassCache, CancellationToken ct)
        {
            if (Mode == Behavior.ThrowTimeout)
                throw new TimeoutException("Upstream OCR request timed out.");
            if (Mode == Behavior.ThrowRateLimit)
            {
                using var handler = new FixedHttpStatusHandler(HttpStatusCode.TooManyRequests, "{\"error\":\"rate_limited\"}");
                using var http = new HttpClient(handler);
                var opts = new OpenAI.OpenAIClientOptions
                {
                    Endpoint = new Uri("https://example.test/v1/"),
                    Transport = new System.ClientModel.Primitives.HttpClientPipelineTransport(http),
                    RetryPolicy = new System.ClientModel.Primitives.ClientRetryPolicy(0)
                };
                var client = new OpenAI.OpenAIClient(new System.ClientModel.ApiKeyCredential("fake-test-key"), opts).GetChatClient("gemini-3.5-flash-lite");
                return InvokeFailingAsync(client);
            }

            lock (BatchSizes) BatchSizes.Add(images.Count);
            if (Mode == Behavior.Initial)
                return Task.FromResult<IReadOnlyList<OcrResult>>(images.Select((_, i) => new OcrResult(initialText(i), confidence)).ToArray());

            return Task.FromResult<IReadOnlyList<OcrResult>>(images.Select((_, i) => i switch
            {
                2 => new OcrResult("..", 0.70),
                _ => new OcrResult($"Clean Re-OCR line {i + 1}", 0.96)
            }).ToArray());
        }

        private static async Task<IReadOnlyList<OcrResult>> InvokeFailingAsync(OpenAI.Chat.ChatClient client)
        {
            await client.CompleteChatAsync("ping");
            return [];
        }
    }

    private sealed class FixedHttpStatusHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }

    private sealed class ThrowingHttpHandler(Func<Exception> createException) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromException<HttpResponseMessage>(createException());
    }

    private static void ReplaceWithLayoutPipeline(
        IServiceCollection services,
        Func<int, IReadOnlyList<LayoutRegion>> detect,
        IPageOcrService ocr)
    {
        services.RemoveAll<PdfEngineReadiness>();
        services.RemoveAll<IDocumentParser>();
        services.RemoveAll<ILayoutDetector>();
        services.RemoveAll<IPdfPageRenderer>();
        services.RemoveAll<IOcrService>();

        services.AddSingleton<PdfEngineReadiness, ReadyPdfEngine>();
        services.AddSingleton<ILayoutDetector>(new StubDetector(detect));
        services.AddSingleton<IPdfPageRenderer>(new StubRenderer());
        services.AddSingleton<IOcrService>(ocr);
        services.AddSingleton<IDocumentParser, MarkdownAndTextParser>();
        services.AddSingleton<IDocumentParser>(sp => ActivatorUtilities.CreateInstance<LayoutDecoupledPdfParser>(sp));
    }

    private static async Task<HttpResponseMessage> SendAdminPostAsync(HttpClient client, string path, object body)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body)
        };
        req.Headers.Add("X-Admin-Key", "test-admin-key");
        return await client.SendAsync(req);
    }

    private static async Task<string> RedeemTokenAsync(HttpClient client, string token)
    {
        var res = await client.PostAsJsonAsync("/api/auth/redeem", new { inviteToken = token });
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
    }

    private static async Task<Guid> UploadTextDocAsync(HttpClient client, string jwt, string fileName, string content)
    {
        using var form = new MultipartFormDataContent();
        var bytes = new ByteArrayContent(Encoding.UTF8.GetBytes(content));
        bytes.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
        form.Add(bytes, "file", fileName);
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/documents") { Content = form };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        var upload = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var json = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var docId = json.GetProperty("id").GetGuid();
        var jobId = json.GetProperty("jobId").GetGuid();

        using var pollReq = new HttpRequestMessage(HttpMethod.Get, $"/api/jobs/{jobId}");
        pollReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        for (var i = 0; i < 40; i++)
        {
            using var jReq = new HttpRequestMessage(HttpMethod.Get, $"/api/jobs/{jobId}");
            jReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            var job = await (await client.SendAsync(jReq)).Content.ReadFromJsonAsync<JsonElement>();
            var st = job.GetProperty("status").GetString();
            if (st is "Ready" or "Failed" or "Cancelled") return docId;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Timed out waiting for job {jobId}");
    }

    private static MultipartFormDataContent CreatePdfForm(string fileName, byte[] pdfBytes)
    {
        var form = new MultipartFormDataContent();
        var bytes = new ByteArrayContent(pdfBytes);
        bytes.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(bytes, "file", fileName);
        return form;
    }

    private static async Task<JsonElement> WaitForJobTerminalAsync(HttpClient client, Guid jobId)
    {
        for (var i = 0; i < 80; i++)
        {
            var job = await client.GetFromJsonAsync<JsonElement>($"/api/jobs/{jobId}");
            var st = job.GetProperty("status").GetString();
            if (st is "Ready" or "Failed" or "Cancelled") return job;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Timed out waiting for job {jobId}");
    }

    private static byte[] CreateSinglePagePdf()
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
        Object("<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        const string content = "q 1 0 0 1 0 0 cm Q\n";
        Object("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents 4 0 R >>");
        Object($"<< /Length {content.Length} >>\nstream\n{content}endstream");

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

    private sealed class StubRenderer : IPdfPageRenderer
    {
        public Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
            (int X, int Y, int Width, int Height)? crop = null)
        {
            using var bitmap = new SKBitmap(200, 200);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.White);
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return Task.FromResult(new OcrPageImageData(encoded.ToArray(), "image/png", new DocumentSourceMeta(Page: page)));
        }
    }

    private sealed class StubDetector(Func<int, IReadOnlyList<LayoutRegion>> detect) : ILayoutDetector, IRawLayoutDetector
    {
        public string? UnavailableReason => null;
        public Task<IReadOnlyList<LayoutRegion>> DetectAsync(byte[] pagePng, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<LayoutRegion>>(detect(1).Where(r => !r.IsNoise).ToArray());
        public Task<IReadOnlyList<LayoutRegion>> DetectAllAsync(byte[] pagePng, CancellationToken ct = default)
            => Task.FromResult(detect(1));
    }

    private sealed class StubBatchOcr(bool failAfterFirstBatch = false) : IOcrService, IPageOcrService
    {
        private int _calls;
        public bool FailAfterFirstBatch { get; set; } = failAfterFirstBatch;

        public Task<OcrResult> ExtractMarkdownAsync(byte[] imageBytes, string mimeType, string contextHint, CancellationToken ct = default)
            => Task.FromResult(new OcrResult("Stub OCR text", 0.94));

        public Task<IReadOnlyList<OcrResult>> ExtractPageAsync(IReadOnlyList<OcrPageImageData> images, string contextHint, bool bypassCache, CancellationToken ct)
        {
            var call = Interlocked.Increment(ref _calls);
            if (FailAfterFirstBatch && call > 1)
                throw new InvalidDataException("Vision OCR response has an invalid schema.");

            return Task.FromResult<IReadOnlyList<OcrResult>>(images.Select((img, idx) =>
                new OcrResult($"Extracted {img.SourceMeta?.RegionType ?? "region"} #{idx + 1}", 0.95)).ToArray());
        }
    }
}
