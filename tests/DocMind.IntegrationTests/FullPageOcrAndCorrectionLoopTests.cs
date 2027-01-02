using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Parsing;
using DocMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace DocMind.IntegrationTests;

public sealed class FullPageOcrAndCorrectionLoopTests
{
    [Fact]
    public void OcrQualityValidator_ValidatesEmbeddedTableAndFormula_AndNeverRoutesFullPageOnScalarConfidence()
    {
        // Embedded malformed HTML table inside a full_page markdown transcript must fail validation.
        var brokenTable = OcrQualityValidator.Validate(
            "# Margin Header\n\n<table><tr><td>SKU-101<td>1200\n\nVAT 8% footnote.",
            "full_page",
            rawConfidence: 0.99,
            needsReviewThreshold: 0.75);
        Assert.False(brokenTable.IsValid);
        Assert.Equal("MalformedHtmlTable", brokenTable.FailureReason);
        Assert.True(brokenTable.ForceNeedsReview);

        // Embedded unbalanced display formula inside full_page must fail validation.
        var brokenMath = OcrQualityValidator.Validate(
            "Section 2\n\n$$E = mc^2\n\nFooter note.",
            "full_page",
            rawConfidence: 0.99,
            needsReviewThreshold: 0.75);
        Assert.False(brokenMath.IsValid);
        Assert.Equal("UnbalancedFormula", brokenMath.FailureReason);
        Assert.True(brokenMath.ForceNeedsReview);

        // Clean full_page markdown with low self-reported scalar confidence MUST NOT trigger NeedsReview.
        var cleanLowConf = OcrQualityValidator.Validate(
            "# Invoice\n\n<table><tr><th>Item</th><th>Total</th></tr><tr><td>Sensor</td><td>1500</td></tr></table>\n\nVAT 8% included.",
            "full_page",
            rawConfidence: 0.40,
            needsReviewThreshold: 0.75);
        Assert.True(cleanLowConf.IsValid);
        Assert.False(cleanLowConf.ForceNeedsReview);
    }

    [PostgresFact]
    public async Task VisionOcr_FullPage_DoesNotEscalateOnScalarConfidence_PersistsCacheProvenance_AndEscalatesOnTruncation()
    {
        using var testDb = TestPostgresDatabase.Create();
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        services.AddScoped<IAccessContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        services.Configure<AiOptions>(o => { o.Provider = "OpenAI"; o.ChatModel = "gpt-6-luna"; });
        services.Configure<AuthOptions>(_ => { });
        services.Configure<IngestionOptions>(o =>
        {
            o.MaxOcrPagesPerDay = 50;
            o.MaxOcrPagesPerFile = 20;
            o.NeedsReviewThreshold = 0.75;
            o.OcrPipelineMode = "fullpage_v2";
        });
        await using var provider = services.BuildServiceProvider();

        var tenantId = Guid.NewGuid();
        const string ownerKey = "user-fullpage-42";
        const string docHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        // 1) Clean full-page output with low scalar confidence (0.35) MUST NOT escalate and MUST persist cache provenance.
        var primaryClean = new StubResponseChatClient(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"markdown":"# Full Page\n\nValid margin text.","confidence":0.35}""")));
        var escalationClient = new StubResponseChatClient(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"markdown":"Should not be called","confidence":0.99}""")));
        var ocr = new VisionLlmOcrService(
            primaryClean,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<AiOptions>>(),
            provider.GetRequiredService<IOptions<AuthOptions>>(),
            provider.GetRequiredService<IOptions<IngestionOptions>>(),
            TimeProvider.System,
            escalationResolver: new StubEscalationResolver(escalationClient, "OpenAI", "gpt-6-pro"));

        var pageImage = new OcrPageImageData(
            [1, 2, 3, 4],
            "image/png",
            new DocumentSourceMeta(Page: 2, RegionType: "full_page", ExtractionMethod: "fullpage_v2"));

        using (OcrIngestionScope.Begin(Guid.NewGuid(), tenantId, prompts: PromptBaselineTests.Session(),
            cacheOwnerKey: ownerKey, contentHash: docHash))
        using (OcrIngestionScope.BeginPage(2))
        {
            var results = await ocr.ExtractPageAsync([pageImage], "fullpage-clean", bypassCache: true);
            Assert.Single(results);
            Assert.False(results[0].ForceNeedsReview);
            Assert.Equal(1, primaryClean.Calls);
            Assert.Equal(0, escalationClient.Calls);
        }

        using (var verifyScope = provider.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            var cached = await db.OcrCacheEntries.IgnoreQueryFilters()
                .SingleOrDefaultAsync(e => e.TenantId == tenantId && e.CacheOwnerKey == ownerKey);
            Assert.NotNull(cached);
            Assert.Equal(docHash, cached.ContentHash);
            Assert.Equal(2, cached.PageNumber);
        }

        // 2) Truncated full-page output (FinishReason == Length) MUST escalate and recover clean transcript.
        var truncatedResp = new ChatResponse(new ChatMessage(ChatRole.Assistant,
            """{"markdown":"# Dense Form\n\nPartial text cut off mid-sentence","confidence":0.98}"""))
        {
            FinishReason = ChatFinishReason.Length
        };
        var recoveredResp = new ChatResponse(new ChatMessage(ChatRole.Assistant,
            """{"markdown":"# Dense Form\n\nComplete transcript with footer.","confidence":0.91}"""))
        {
            FinishReason = ChatFinishReason.Stop
        };
        var primaryTruncated = new StubResponseChatClient(truncatedResp);
        var escRecovered = new StubResponseChatClient(recoveredResp);
        var ocrTrunc = new VisionLlmOcrService(
            primaryTruncated,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IOptions<AiOptions>>(),
            provider.GetRequiredService<IOptions<AuthOptions>>(),
            provider.GetRequiredService<IOptions<IngestionOptions>>(),
            TimeProvider.System,
            escalationResolver: new StubEscalationResolver(escRecovered, "OpenAI", "gpt-6-pro"));

        using (OcrIngestionScope.Begin(Guid.NewGuid(), tenantId, prompts: PromptBaselineTests.Session(),
            cacheOwnerKey: ownerKey, contentHash: docHash))
        using (OcrIngestionScope.BeginPage(3))
        {
            var tel = new OcrBatchTelemetry(1);
            IReadOnlyList<OcrResult> res;
            using (OcrIngestionScope.BeginBatchTelemetry(tel))
                res = await ocrTrunc.ExtractPageAsync(
                    [new OcrPageImageData([9, 8, 7, 6], "image/png", new DocumentSourceMeta(Page: 3, RegionType: "full_page", ExtractionMethod: "fullpage_v2"))],
                    "fullpage-truncated",
                    bypassCache: true);
            Assert.Equal(1, escRecovered.Calls);
            Assert.True(tel.Regions[0]?.Escalated);
            Assert.Equal("TruncatedOutput", tel.Regions[0]?.EscalationReason);
            Assert.Contains("Complete transcript with footer.", res[0].MarkdownText);
        }
    }

    [PostgresFact]
    public async Task FullPageV2Pipeline_SplitsTypedSegments_PopulatesStructuredTables_AndEnforcesTenantQualityPolicies()
    {
        var ocrByHint = new StubFullPageOcr();
        using var factory = new FullPageV2WebFactory(ocrByHint);
        using var client = factory.CreateClient();

        // Readiness must succeed in fullpage_v2 even when doclayout_yolo.onnx does NOT exist.
        var readiness = factory.Services.GetRequiredService<PdfEngineReadiness>();
        Assert.Null(await readiness.GetUnavailableReasonAsync());

        // 1) Clean full-page PDF with mixed prose, margin VAT footnote, HTML pricing table, and display formula.
        var cleanPdfId = await UploadPdfAndWaitAsync(client, "clean-quote.pdf", CreateTinyPdf());

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            var doc = await db.Documents.IgnoreQueryFilters().SingleAsync(d => d.Id == cleanPdfId);
            Assert.Equal("fullpage_v2", doc.OcrPipelineMode);
            Assert.Equal(OcrQualityStatus.Verified, doc.OcrQualityStatus);
            Assert.Equal(0, doc.NeedsReviewPageCount);

            var job = await db.IngestionJobs.IgnoreQueryFilters().OrderByDescending(j => j.CreatedAtUtc).FirstAsync(j => j.DocumentId == cleanPdfId);
            var stageSummary = PdfStageProgressTracker.Parse(job.StageProgressJson);
            Assert.NotNull(stageSummary);
            Assert.Equal("Skipped", stageSummary.Layout.Status);

            var chunks = await db.Chunks.IgnoreQueryFilters().Where(c => c.DocumentId == cleanPdfId).ToListAsync();
            Assert.NotEmpty(chunks);
            Assert.Contains(chunks, c => c.Content.Contains("VAT 8% margin footnote", StringComparison.Ordinal));
            Assert.Contains(chunks, c => c.Content.Contains("E = mc^2", StringComparison.Ordinal));
            Assert.All(chunks, c =>
            {
                var meta = DocumentSourceMeta.Deserialize(c.SourceMetaJson);
                Assert.Null(meta?.Bbox);
                Assert.Equal(1, meta?.Page);
            });

            // Extracted HTML table must feed spreadsheet_sheets & StructuredTableQueryService.
            var sheets = await db.Sheets.IgnoreQueryFilters().Where(s => s.DocumentId == cleanPdfId).ToListAsync();
            Assert.NotEmpty(sheets);
            var tableSvc = scope.ServiceProvider.GetRequiredService<IStructuredTableQueryService>();
            var queryResult = await tableSvc.TryAnswerAsync(
                "SUM(Total)",
                new RetrievalScope(doc.NotebookId, DocumentId: null, DocumentIds: [cleanPdfId], NodeIds: null));
            Assert.NotNull(queryResult);
            Assert.Contains("350", queryResult.Text);
        }

        // 2) Flawed PDF (malformed unclosed HTML table) under default ServeWithWarning -> ready_with_warnings & searchable with diagnostics.
        var flawedPdfId = await UploadPdfAndWaitAsync(client, "flawed-table.pdf", CreateTinyPdf("Flawed marker"));
        var docs = await client.GetFromJsonAsync<JsonElement[]>("/api/documents");
        var flawedDocJson = Assert.Single(docs!, d => d.GetProperty("id").GetGuid() == flawedPdfId);
        Assert.Equal("NeedsReview", flawedDocJson.GetProperty("ocrQualityStatus").GetString());
        Assert.Equal("ready_with_warnings", flawedDocJson.GetProperty("lifecycleStatus").GetString());
        Assert.True(flawedDocJson.GetProperty("needsReviewPageCount").GetInt32() >= 1);

        var chatRes = await client.PostAsJsonAsync("/api/chat/stream",
            new ChatRequest("Summarize the flawed table document", DocumentIds: [flawedPdfId]));
        Assert.Equal(HttpStatusCode.OK, chatRes.StatusCode);
        var sseText = await chatRes.Content.ReadAsStringAsync();
        Assert.Contains("documentDiagnostics", sseText, StringComparison.Ordinal);
        Assert.Contains("ready_with_warnings", sseText, StringComparison.Ordinal);

        // 3) Switch tenant policy to HoldForAdminReview -> flawed doc is excluded from retrieval until Admin approves!
        var demoTenantId = factory.Services.GetRequiredService<IOptions<AuthOptions>>().Value.DemoTenantId;
        var holdRes = await client.PutAsJsonAsync($"/api/admin/tenants/{demoTenantId}",
            new UpdateTenantPolicyRequest(LowOcrQualityAction: LowOcrQualityAction.HoldForAdminReview));
        Assert.Equal(HttpStatusCode.OK, holdRes.StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
            var hitsHeld = await store.HybridSearchAsync(
                "flawed", new float[1536], 5, documentIds: [flawedPdfId]);
            Assert.Empty(hitsHeld);
        }

        // Admin approves the held document -> immediately becomes Verified and searchable!
        var approveRes = await client.PostAsJsonAsync(
            $"/api/admin/ocr-inspector/documents/{flawedPdfId}/approve",
            new AdminDocumentQualityActionRequest("Reviewed manually"));
        Assert.Equal(HttpStatusCode.OK, approveRes.StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
            var hitsApproved = await store.HybridSearchAsync(
                "flawed", new float[1536], 5, documentIds: [flawedPdfId]);
            Assert.NotEmpty(hitsApproved);
        }

        // 4) Switch tenant policy to RejectRequestReupload -> newly uploaded flawed PDF becomes Rejected and excluded.
        var rejectPolicyRes = await client.PutAsJsonAsync($"/api/admin/tenants/{demoTenantId}",
            new UpdateTenantPolicyRequest(LowOcrQualityAction: LowOcrQualityAction.RejectRequestReupload));
        Assert.Equal(HttpStatusCode.OK, rejectPolicyRes.StatusCode);

        var rejectedPdfId = await UploadPdfAndWaitAsync(client, "flawed-rejected.pdf", CreateTinyPdf("Rejected marker"));
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            var rejectedDoc = await db.Documents.IgnoreQueryFilters().SingleAsync(d => d.Id == rejectedPdfId);
            Assert.Equal(OcrQualityStatus.Rejected, rejectedDoc.OcrQualityStatus);

            var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
            var hitsRejected = await store.HybridSearchAsync(
                "flawed", new float[1536], 5, documentIds: [rejectedPdfId]);
            Assert.Empty(hitsRejected);
        }
    }

    private static async Task<Guid> UploadPdfAndWaitAsync(HttpClient client, string fileName, byte[] pdfBytes)
    {
        using var form = new MultipartFormDataContent();
        using var bytes = new ByteArrayContent(pdfBytes);
        bytes.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(bytes, "file", fileName);
        var upload = await client.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var body = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var jobId = body.GetProperty("jobId").GetGuid();
        var docId = body.GetProperty("id").GetGuid();
        for (var i = 0; i < 80; i++)
        {
            var poll = await client.GetFromJsonAsync<JsonElement>($"/api/jobs/{jobId}");
            var status = poll.GetProperty("status").GetString();
            if (status == "Ready") return docId;
            if (status == "Failed") throw new InvalidOperationException($"PDF upload job failed: {poll}");
            await Task.Delay(50);
        }
        throw new TimeoutException("PDF upload job timed out.");
    }

    private static byte[] CreateTinyPdf(string comment = "DocMindFullPage")
    {
        // Minimal valid single-page PDF 1.4 with distinct comment for unique content hash.
        var sb = new StringBuilder();
        sb.Append("%PDF-1.4\n%").Append(comment).Append('\n');
        var offsets = new List<int>();
        void Obj(string body) { offsets.Add(sb.Length); sb.Append(body); }
        Obj("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        Obj("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");
        Obj("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] >>\nendobj\n");
        var xrefPos = sb.Length;
        sb.Append($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
            sb.Append(offset.ToString("D10")).Append(" 00000 n \n");
        sb.Append($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private sealed class FullPageV2WebFactory(IOcrService ocr) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var db = TestPostgresDatabase.Create();
            var objectRoot = Directory.CreateTempSubdirectory("docmind-fullpage-objects-");
            builder.UseSetting("Ai:Provider", "Mock");
            builder.UseSetting("Ai:ApiKey", "");
            builder.UseSetting("Ingestion:OcrPipelineMode", "fullpage_v2");
            builder.UseSetting("Ingestion:LayoutModelPath", Path.Combine(objectRoot.FullName, "does-not-exist-yolo.onnx"));
            builder.UseSetting("Persistence:AutoMigrateOnStartup", "false");
            builder.UseSetting("Storage:LocalRoot", objectRoot.FullName);
            builder.UseSetting("ConnectionStrings:DefaultConnection", db.ConnectionString);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IPdfPageRenderer>();
                services.AddSingleton<IPdfPageRenderer, TinyPngPdfRenderer>();
                services.RemoveAll<IOcrService>();
                services.AddSingleton(ocr);
                services.RemoveAll<PdfEngineReadiness>();
                services.AddSingleton(sp => new PdfEngineReadiness(
                    detector: null,
                    ocr: sp.GetRequiredService<IOcrService>(),
                    ai: Options.Create(new AiOptions { Provider = "OpenAI", ApiKey = "sk-test-ready" }),
                    ingestion: sp.GetRequiredService<IOptions<IngestionOptions>>(),
                    workersEnabled: true));
                services.AddSingleton(db);
                services.AddSingleton<IHostedService>(_ => new CleanupGuard(db, objectRoot.FullName));
            });
        }
    }

    private sealed class CleanupGuard(TestPostgresDatabase db, string dir) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken)
        {
            db.Dispose();
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            return Task.CompletedTask;
        }
    }

    private sealed class TinyPngPdfRenderer : IPdfPageRenderer
    {
        private static readonly byte[] Png = CreatePng();
        public Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
            (int X, int Y, int Width, int Height)? crop = null)
            => Task.FromResult(new OcrPageImageData(Png, "image/png", new DocumentSourceMeta(Page: page)));

        private static byte[] CreatePng()
        {
            using var bmp = new SKBitmap(64, 64);
            bmp.Erase(SKColors.White);
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 80);
            return data.ToArray();
        }
    }

    private sealed class StubFullPageOcr : IOcrService
    {
        public Task<OcrResult> ExtractMarkdownAsync(byte[] imageBytes, string mimeType, string contextHint, CancellationToken ct = default)
        {
            if (contextHint.Contains("flawed", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new OcrResult(
                    "# Flawed Document\n\n<table><tr><td>Broken Item<td>100\n\nMargin note present.",
                    Confidence: 0.96));
            }

            return Task.FromResult(new OcrResult(
                """
                # Vendor Quotation Q4

                <table>
                  <tr><th>Item</th><th>Qty</th><th>Total</th></tr>
                  <tr><td>Valve A</td><td>2</td><td>150</td></tr>
                  <tr><td>Pump B</td><td>1</td><td>200</td></tr>
                </table>

                $$E = mc^2$$

                VAT 8% margin footnote at bottom edge.
                """,
                Confidence: 0.42));
        }
    }

    private sealed class StubResponseChatClient(params ChatResponse[] responses) : IChatClient
    {
        private int _index;
        public int Calls => _index;
        public ChatClientMetadata Metadata { get; } = new("stub-ocr");
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var resp = responses[Math.Min(_index, responses.Length - 1)];
            _index++;
            return Task.FromResult(resp);
        }
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class StubEscalationResolver(IChatClient client, string provider, string model) : IOcrEscalationResolver
    {
        public ValueTask<(IChatClient Client, string Provider, string Model)?> TryResolveAsync(string primaryProvider, string primaryModel, CancellationToken ct = default)
            => ValueTask.FromResult<(IChatClient, string, string)?>((client, provider, model));
    }
}
