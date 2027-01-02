using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Parsing;
using DocMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace DocMind.IntegrationTests;

public sealed class PdfStagePipelineTests
{
    [PostgresFact]
    public async Task FailedLatestDocument_CanReprocessWithAutoResume_AndInvalidStageReturnsBadRequest_WhileSupersededConflicts()
    {
        var ocr = new CountingPageOcr(failPage: 2);
        var renderer = new CountingRenderer();
        var detector = new CountingDetector(_ => [new LayoutRegion("plain_text", 20, 20, 180, 100, 0.96)]);
        var storageRoot = Directory.CreateTempSubdirectory("docmind-stage-red1-");
        try
        {
            using var root = new DocMindWebFactory();
            using var factory = WithStubPipeline(root, storageRoot.FullName, renderer, detector, ocr);
            using var client = factory.CreateClient();

            var pdf = CreateMultiPagePdf(2);
            using var uploadRes = await client.PostAsync("/api/documents", CreatePdfForm("turing-part.pdf", pdf));
            Assert.Equal(HttpStatusCode.Accepted, uploadRes.StatusCode);
            var upload = await uploadRes.Content.ReadFromJsonAsync<JsonElement>();
            var v1Id = upload.GetProperty("id").GetGuid();
            var v1JobId = upload.GetProperty("jobId").GetGuid();

            var failedJob = await WaitForJobTerminalAsync(client, v1JobId);
            Assert.Equal("Failed", failedJob.GetProperty("status").GetString());
            Assert.True(failedJob.TryGetProperty("stages", out var failedStages), failedJob.GetRawText());
            Assert.True(failedStages.GetProperty("ocr").GetProperty("status").GetString() == "Failed", failedJob.GetRawText());

            // Invalid fromStage query value must return 400 BadRequest
            using var badStageRes = await client.PostAsync($"/api/documents/{v1Id:D}/reprocess?fromStage=bogus", null);
            Assert.Equal(HttpStatusCode.BadRequest, badStageRes.StatusCode);

            // Latest failed document must be reprocessable by the owner directly with ?fromStage=auto
            ocr.FailPage = null;
            using var retryRes = await client.PostAsync($"/api/documents/{v1Id:D}/reprocess?fromStage=auto", null);
            Assert.Equal(HttpStatusCode.Accepted, retryRes.StatusCode);
            var retryJson = await retryRes.Content.ReadFromJsonAsync<JsonElement>();
            var v2Id = retryJson.GetProperty("id").GetGuid();
            var v2JobId = retryJson.GetProperty("jobId").GetGuid();
            Assert.Equal(2, retryJson.GetProperty("version").GetInt32());

            var readyJob = await WaitForJobTerminalAsync(client, v2JobId);
            Assert.Equal("Ready", readyJob.GetProperty("status").GetString());
            Assert.True(readyJob.TryGetProperty("stages", out var readyStages));
            Assert.Equal("Ready", readyStages.GetProperty("embed").GetProperty("status").GetString());

            // Superseded v1 must still reject reprocess with 409 Conflict
            using var staleRes = await client.PostAsync($"/api/documents/{v1Id:D}/reprocess?fromStage=auto", null);
            Assert.Equal(HttpStatusCode.Conflict, staleRes.StatusCode);
        }
        finally
        {
            storageRoot.Delete(recursive: true);
        }
    }

    [PostgresFact]
    public async Task PartialStage3Failure_AutoReprocess_ReusesStage1RenderStage2LayoutAndCompletedPages()
    {
        var ocr = new CountingPageOcr(failPage: 2);
        var renderer = new CountingRenderer();
        var detector = new CountingDetector(_ => [new LayoutRegion("figure", 30, 30, 170, 130, 0.95)]);
        var storageRoot = Directory.CreateTempSubdirectory("docmind-stage-red2-");
        try
        {
            using var root = new DocMindWebFactory();
            using var factory = WithStubPipeline(root, storageRoot.FullName, renderer, detector, ocr);
            using var client = factory.CreateClient();

            var pdf = CreateMultiPagePdf(2);
            using var uploadRes = await client.PostAsync("/api/documents", CreatePdfForm("partial-ocr.pdf", pdf));
            var upload = await uploadRes.Content.ReadFromJsonAsync<JsonElement>();
            var v1Id = upload.GetProperty("id").GetGuid();
            var v1JobId = upload.GetProperty("jobId").GetGuid();

            var failedJob = await WaitForJobTerminalAsync(client, v1JobId);
            Assert.Equal("Failed", failedJob.GetProperty("status").GetString());
            Assert.Equal(2, renderer.Calls);
            Assert.Equal(2, detector.Calls);

            renderer.Reset();
            detector.Reset();
            ocr.ResetCalls();
            ocr.FailPage = null;

            using var retryRes = await client.PostAsync($"/api/admin/ocr-inspector/documents/{v1Id:D}/reprocess?fromStage=auto", null);
            Assert.Equal(HttpStatusCode.Accepted, retryRes.StatusCode);
            var retryJson = await retryRes.Content.ReadFromJsonAsync<JsonElement>();
            var v2JobId = retryJson.GetProperty("jobId").GetGuid();
            var readyJob = await WaitForJobTerminalAsync(client, v2JobId);
            Assert.Equal("Ready", readyJob.GetProperty("status").GetString());

            // Stage 1 and Stage 2 must be completely skipped; Stage 3 runs ONLY page 2
            Assert.Equal(0, renderer.Calls);
            Assert.Equal(0, detector.Calls);
            Assert.Equal([2], ocr.ExecutedPages.ToArray());
        }
        finally
        {
            storageRoot.Delete(recursive: true);
        }
    }

    [PostgresFact]
    public async Task ReprocessFromStageEmbed_SkipsRenderLayoutOcr_AndPopulatesNewVersionAssets()
    {
        var ocr = new CountingPageOcr();
        var renderer = new CountingRenderer();
        var detector = new CountingDetector(_ => [new LayoutRegion("figure", 25, 25, 165, 135, 0.96)]);
        var storageRoot = Directory.CreateTempSubdirectory("docmind-stage-red3-");
        try
        {
            using var root = new DocMindWebFactory();
            using var factory = WithStubPipeline(root, storageRoot.FullName, renderer, detector, ocr);
            using var client = factory.CreateClient();

            var pdf = CreateMultiPagePdf(2);
            using var uploadRes = await client.PostAsync("/api/documents", CreatePdfForm("embed-only.pdf", pdf));
            var upload = await uploadRes.Content.ReadFromJsonAsync<JsonElement>();
            var v1Id = upload.GetProperty("id").GetGuid();
            var v1Job = await WaitForJobTerminalAsync(client, upload.GetProperty("jobId").GetGuid());
            Assert.True(v1Job.GetProperty("status").GetString() == "Ready", v1Job.GetRawText());

            renderer.Reset();
            detector.Reset();
            ocr.ResetCalls();

            using var embedRes = await client.PostAsync($"/api/documents/{v1Id:D}/reprocess?fromStage=embed", null);
            Assert.Equal(HttpStatusCode.Accepted, embedRes.StatusCode);
            var v2 = await embedRes.Content.ReadFromJsonAsync<JsonElement>();
            var v2Id = v2.GetProperty("id").GetGuid();
            var v2Job = await WaitForJobTerminalAsync(client, v2.GetProperty("jobId").GetGuid());
            Assert.Equal("Ready", v2Job.GetProperty("status").GetString());

            Assert.Equal(0, renderer.Calls);
            Assert.Equal(0, detector.Calls);
            Assert.Empty(ocr.ExecutedPages);

            var chunks = await client.GetFromJsonAsync<JsonElement>($"/api/documents/{v2Id:D}/chunks");
            var firstFigure = Assert.Single(chunks.EnumerateArray(), c => c.GetProperty("pageNumber").GetInt32() == 1);
            var assetUrl = firstFigure.GetProperty("sourceMeta").GetProperty("figureUrl").GetString();
            Assert.False(string.IsNullOrWhiteSpace(assetUrl));
            using var imgRes = await client.GetAsync(assetUrl);
            Assert.Equal(HttpStatusCode.OK, imgRes.StatusCode);
        }
        finally
        {
            storageRoot.Delete(recursive: true);
        }
    }

    [PostgresFact]
    public async Task StageCacheInvalidation_FromStageLayoutOrOcrOrPromptChange_ReRunsDownstreamOnly()
    {
        var ocr = new CountingPageOcr();
        var renderer = new CountingRenderer();
        var detector = new CountingDetector(_ => [new LayoutRegion("plain_text", 20, 20, 180, 100, 0.96)]);
        var prompts = await FixedPromptSource.FromSeed().ReadAsync(default);
        var mutablePrompts = new MutablePromptMapSource(prompts);
        var storageRoot = Directory.CreateTempSubdirectory("docmind-stage-red4-");
        try
        {
            using var root = new DocMindWebFactory();
            using var factory = root.WithWebHostBuilder(b =>
            {
                b.UseSetting("Storage:LocalRoot", storageRoot.FullName);
                b.UseSetting("Ingestion:MaxOcrParallelism", "1");
                b.ConfigureTestServices(services =>
                {
                    services.RemoveAll<PdfEngineReadiness>();
                    services.RemoveAll<IDocumentParser>();
                    services.RemoveAll<ILayoutDetector>();
                    services.RemoveAll<IPdfPageRenderer>();
                    services.RemoveAll<IOcrService>();
                    services.RemoveAll<IPromptSource>();
                    services.AddSingleton<PdfEngineReadiness, ReadyPdfEngine>();
                    services.AddSingleton<ILayoutDetector>(detector);
                    services.AddSingleton<IPdfPageRenderer>(renderer);
                    services.AddSingleton<IOcrService>(ocr);
                    services.AddSingleton<IPromptSource>(mutablePrompts);
                    services.AddSingleton<IDocumentParser>(sp => ActivatorUtilities.CreateInstance<LayoutDecoupledPdfParser>(sp));
                });
            });
            using var client = factory.CreateClient();

            var pdf = CreateMultiPagePdf(2);
            using var uploadRes = await client.PostAsync("/api/documents", CreatePdfForm("selective-rerun.pdf", pdf));
            var upload = await uploadRes.Content.ReadFromJsonAsync<JsonElement>();
            var v1Id = upload.GetProperty("id").GetGuid();
            var v1Job = await WaitForJobTerminalAsync(client, upload.GetProperty("jobId").GetGuid());
            Assert.True(v1Job.GetProperty("status").GetString() == "Ready", v1Job.GetRawText());

            // Explicit fromStage=layout skips Stage 1 (Render) and runs Stage 2 (Layout) + Stage 3/4
            renderer.Reset();
            detector.Reset();
            ocr.ResetCalls();
            using var layoutRes = await client.PostAsync($"/api/documents/{v1Id:D}/reprocess?fromStage=layout", null);
            Assert.Equal(HttpStatusCode.Accepted, layoutRes.StatusCode);
            var v2 = await layoutRes.Content.ReadFromJsonAsync<JsonElement>();
            var v2Id = v2.GetProperty("id").GetGuid();
            Assert.Equal("Ready", (await WaitForJobTerminalAsync(client, v2.GetProperty("jobId").GetGuid())).GetProperty("status").GetString());
            Assert.Equal(0, renderer.Calls);
            Assert.Equal(2, detector.Calls);

            // Explicit fromStage=ocr skips Stage 1 & 2, runs Stage 3 with bypassCache=true
            renderer.Reset();
            detector.Reset();
            ocr.ResetCalls();
            using var ocrRes = await client.PostAsync($"/api/documents/{v2Id:D}/reprocess?fromStage=ocr", null);
            Assert.Equal(HttpStatusCode.Accepted, ocrRes.StatusCode);
            var v3 = await ocrRes.Content.ReadFromJsonAsync<JsonElement>();
            var v3Id = v3.GetProperty("id").GetGuid();
            Assert.Equal("Ready", (await WaitForJobTerminalAsync(client, v3.GetProperty("jobId").GetGuid())).GetProperty("status").GetString());
            Assert.Equal(0, renderer.Calls);
            Assert.Equal(0, detector.Calls);
            Assert.Equal([1, 2], ocr.ExecutedPages.Order().ToArray());
            Assert.All(ocr.SeenBypassCache, flag => Assert.True(flag));

            // Prompt change under Auto skips Stage 1 & 2, misses Stage 3 cleanly
            renderer.Reset();
            detector.Reset();
            ocr.ResetCalls();
            mutablePrompts.BumpVisionTextPrompt();
            using var promptAutoRes = await client.PostAsync($"/api/documents/{v3Id:D}/reprocess?fromStage=auto", null);
            Assert.Equal(HttpStatusCode.Accepted, promptAutoRes.StatusCode);
            var v4 = await promptAutoRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Ready", (await WaitForJobTerminalAsync(client, v4.GetProperty("jobId").GetGuid())).GetProperty("status").GetString());
            Assert.Equal(0, renderer.Calls);
            Assert.Equal(0, detector.Calls);
            Assert.Equal([1, 2], ocr.ExecutedPages.Order().ToArray());
        }
        finally
        {
            storageRoot.Delete(recursive: true);
        }
    }

    [PostgresFact]
    public async Task StageGarbageCollection_PreservesSharedHashAcrossVersions_DeletesWhenLastRemoved_AndIsolatesTenants()
    {
        var ocr = new CountingPageOcr();
        var renderer = new CountingRenderer();
        var detector = new CountingDetector(_ => [new LayoutRegion("plain_text", 20, 20, 180, 100, 0.96)]);
        var storageRoot = Directory.CreateTempSubdirectory("docmind-stage-red5-");
        try
        {
            using var root = new EnforcedAuthWebFactory();
            using var factory = root.WithWebHostBuilder(b =>
            {
                b.UseSetting("Storage:LocalRoot", storageRoot.FullName);
                b.UseSetting("Ingestion:MaxOcrParallelism", "1");
                b.ConfigureTestServices(services =>
                {
                    services.RemoveAll<PdfEngineReadiness>();
                    services.RemoveAll<IDocumentParser>();
                    services.RemoveAll<ILayoutDetector>();
                    services.RemoveAll<IPdfPageRenderer>();
                    services.RemoveAll<IOcrService>();
                    services.AddSingleton<PdfEngineReadiness, ReadyPdfEngine>();
                    services.AddSingleton<ILayoutDetector>(detector);
                    services.AddSingleton<IPdfPageRenderer>(renderer);
                    services.AddSingleton<IOcrService>(ocr);
                    services.AddSingleton<IDocumentParser>(sp => ActivatorUtilities.CreateInstance<LayoutDecoupledPdfParser>(sp));
                });
            });
            using var client = factory.CreateClient();

            var (tenantA, jwtA) = await CreateTenantAsync(client, "Tenant A");
            var (tenantB, jwtB) = await CreateTenantAsync(client, "Tenant B");

            var pdf = CreateMultiPagePdf(2);
            var contentHash = Convert.ToHexStringLower(SHA256.HashData(pdf));

            // Tenant A uploads v1 -> creates Tenant A's stage folder
            var (v1Id, v1JobId) = await UploadPdfAsync(client, jwtA, "shared.pdf", pdf);
            Assert.Equal("Ready", (await WaitForJobTerminalAsync(client, v1JobId, jwtA)).GetProperty("status").GetString());
            var tenantAStageRoot = Path.Combine(storageRoot.FullName, "tenants", tenantA.ToString("N"), "pdf-stages");
            string? FindHashDir(string stageRoot) => Directory.Exists(stageRoot)
                ? Directory.EnumerateDirectories(stageRoot, contentHash, SearchOption.AllDirectories).FirstOrDefault()
                : null;
            var tenantAStageDir = FindHashDir(tenantAStageRoot);
            Assert.NotNull(tenantAStageDir);
            Assert.True(Directory.Exists(tenantAStageDir));

            // Tenant B uploads identical PDF bytes -> MUST NOT read Tenant A's stage artifacts
            renderer.Reset();
            detector.Reset();
            var (bId, bJobId) = await UploadPdfAsync(client, jwtB, "shared.pdf", pdf);
            Assert.Equal("Ready", (await WaitForJobTerminalAsync(client, bJobId, jwtB)).GetProperty("status").GetString());
            Assert.Equal(2, renderer.Calls);
            Assert.Equal(2, detector.Calls);

            // Tenant A reprocesses v1 -> v2, then deletes v1: stage directory MUST stay for v2
            using var repReq = new HttpRequestMessage(HttpMethod.Post, $"/api/documents/{v1Id:D}/reprocess?fromStage=auto");
            repReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwtA);
            using var repRes = await client.SendAsync(repReq);
            Assert.Equal(HttpStatusCode.Accepted, repRes.StatusCode);
            var v2 = await repRes.Content.ReadFromJsonAsync<JsonElement>();
            var v2Id = v2.GetProperty("id").GetGuid();
            Assert.Equal("Ready", (await WaitForJobTerminalAsync(client, v2.GetProperty("jobId").GetGuid(), jwtA)).GetProperty("status").GetString());

            using var delV1 = new HttpRequestMessage(HttpMethod.Delete, $"/api/documents/{v1Id:D}");
            delV1.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwtA);
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(delV1)).StatusCode);
            Assert.True(Directory.Exists(tenantAStageDir));

            // Deleting last Tenant A document referencing contentHash removes Tenant A's stage folder
            using var delV2 = new HttpRequestMessage(HttpMethod.Delete, $"/api/documents/{v2Id:D}");
            delV2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwtA);
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(delV2)).StatusCode);
            Assert.False(Directory.Exists(tenantAStageDir));

            // Tenant B's own stage directory remains intact until Tenant B deletes its doc
            var tenantBStageDir = FindHashDir(Path.Combine(storageRoot.FullName, "tenants", tenantB.ToString("N"), "pdf-stages"));
            Assert.NotNull(tenantBStageDir);
            Assert.True(Directory.Exists(tenantBStageDir));
            using var delB = new HttpRequestMessage(HttpMethod.Delete, $"/api/documents/{bId:D}");
            delB.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwtB);
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(delB)).StatusCode);
        }
        finally
        {
            storageRoot.Delete(recursive: true);
        }
    }

    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> WithStubPipeline(
        DocMindWebFactory root,
        string storageRoot,
        IPdfPageRenderer renderer,
        ILayoutDetector detector,
        IOcrService ocr)
        => root.WithWebHostBuilder(b =>
        {
            b.UseSetting("Storage:LocalRoot", storageRoot);
            b.UseSetting("Ingestion:MaxOcrParallelism", "1");
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<PdfEngineReadiness>();
                services.RemoveAll<IDocumentParser>();
                services.RemoveAll<ILayoutDetector>();
                services.RemoveAll<IPdfPageRenderer>();
                services.RemoveAll<IOcrService>();
                services.AddSingleton<PdfEngineReadiness, ReadyPdfEngine>();
                services.AddSingleton<ILayoutDetector>(detector);
                services.AddSingleton<IPdfPageRenderer>(renderer);
                services.AddSingleton<IOcrService>(ocr);
                services.AddSingleton<IDocumentParser>(sp => ActivatorUtilities.CreateInstance<LayoutDecoupledPdfParser>(sp));
            });
        });

    private static async Task<(Guid TenantId, string Jwt)> CreateTenantAsync(HttpClient client, string label)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/admin/accounts")
        {
            Content = JsonContent.Create(new
            {
                label, maxNotebooks = 2, maxDocuments = 10, maxFileSizeBytes = 2 * 1024 * 1024,
                maxRequestsPerDay = 50, ttlHours = 24, seedSampleDocs = false
            })
        };
        req.Headers.Add("X-Admin-Key", "test-admin-key");
        using var res = await client.SendAsync(req);
        res.EnsureSuccessStatusCode();
        var account = await res.Content.ReadFromJsonAsync<JsonElement>();
        var tenantId = account.GetProperty("tenantId").GetGuid();
        var token = account.GetProperty("inviteToken").GetString()!;

        using var redeem = await client.PostAsJsonAsync("/api/auth/redeem", new { inviteToken = token });
        redeem.EnsureSuccessStatusCode();
        var session = await redeem.Content.ReadFromJsonAsync<JsonElement>();
        return (tenantId, session.GetProperty("token").GetString()!);
    }

    private static async Task<(Guid DocId, Guid JobId)> UploadPdfAsync(HttpClient client, string jwt, string fileName, byte[] bytes)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/documents") { Content = CreatePdfForm(fileName, bytes) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var res = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        return (json.GetProperty("id").GetGuid(), json.GetProperty("jobId").GetGuid());
    }

    private static MultipartFormDataContent CreatePdfForm(string fileName, byte[] pdfBytes)
    {
        var form = new MultipartFormDataContent();
        var bytes = new ByteArrayContent(pdfBytes);
        bytes.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(bytes, "file", fileName);
        return form;
    }

    private static async Task<JsonElement> WaitForJobTerminalAsync(HttpClient client, Guid jobId, string? jwt = null)
    {
        for (var i = 0; i < 160; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"/api/jobs/{jobId:D}");
            if (!string.IsNullOrWhiteSpace(jwt))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            using var res = await client.SendAsync(req);
            res.EnsureSuccessStatusCode();
            var job = await res.Content.ReadFromJsonAsync<JsonElement>();
            var st = job.GetProperty("status").GetString();
            if (st is "Ready" or "Failed" or "Cancelled") return job;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Timed out waiting for job {jobId}");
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
        var kidRefs = string.Join(' ', Enumerable.Range(0, pageCount).Select(i => $"{3 + i * 2} 0 R"));
        Object($"<< /Type /Pages /Kids [{kidRefs}] /Count {pageCount} >>");

        for (var p = 0; p < pageCount; p++)
        {
            var pageObj = 3 + p * 2;
            var contentObj = pageObj + 1;
            var content = $"q 1 0 0 1 0 0 cm Q\n";
            Object($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 400] /Contents {contentObj} 0 R >>");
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

    private sealed class CountingRenderer : IPdfPageRenderer
    {
        private int _calls;
        public int Calls => _calls;
        public void Reset() => Interlocked.Exchange(ref _calls, 0);

        public Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
            (int X, int Y, int Width, int Height)? crop = null)
        {
            Interlocked.Increment(ref _calls);
            using var bitmap = new SKBitmap(200, 200);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(new SKColor((byte)(40 + page * 30), 210, 240));
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return Task.FromResult(new OcrPageImageData(encoded.ToArray(), "image/png", new DocumentSourceMeta(Page: page)));
        }
    }

    private sealed class CountingDetector(Func<int, IReadOnlyList<LayoutRegion>> detect) : ILayoutDetector, IRawLayoutDetector
    {
        private int _calls;
        public int Calls => _calls;
        public string? UnavailableReason => null;
        public void Reset() => Interlocked.Exchange(ref _calls, 0);

        public Task<IReadOnlyList<LayoutRegion>> DetectAsync(byte[] pagePng, CancellationToken ct = default)
            => DetectAllAsync(pagePng, ct);

        public Task<IReadOnlyList<LayoutRegion>> DetectAllAsync(byte[] pagePng, CancellationToken ct = default)
        {
            var count = Interlocked.Increment(ref _calls);
            return Task.FromResult(detect(count));
        }
    }

    private sealed class CountingPageOcr(int? failPage = null) : IOcrService, IPageOcrService
    {
        public int? FailPage { get; set; } = failPage;
        public ConcurrentQueue<int> ExecutedPages { get; } = new();
        public ConcurrentQueue<bool> SeenBypassCache { get; } = new();
        public void ResetCalls()
        {
            ExecutedPages.Clear();
            SeenBypassCache.Clear();
        }

        public Task<OcrResult> ExtractMarkdownAsync(byte[] imageBytes, string mimeType, string contextHint, CancellationToken ct = default)
            => Task.FromResult(new OcrResult($"Single {contextHint}", 0.94));

        public Task<IReadOnlyList<OcrResult>> ExtractPageAsync(IReadOnlyList<OcrPageImageData> images, string contextHint, bool bypassCache, CancellationToken ct)
        {
            var page = images.FirstOrDefault()?.SourceMeta?.Page ?? 1;
            ExecutedPages.Enqueue(page);
            SeenBypassCache.Enqueue(bypassCache);
            if (FailPage == page)
                throw new InvalidDataException($"Simulated transient Vision OCR failure on page {page}.");

            return Task.FromResult<IReadOnlyList<OcrResult>>(images.Select((img, idx) =>
                new OcrResult($"Extracted p{page} {img.SourceMeta?.RegionType ?? "text"} #{idx + 1}", 0.95)).ToArray());
        }
    }

    private sealed class MutablePromptMapSource(FrozenDictionary<string, PromptVersion> initial) : IPromptSource
    {
        private FrozenDictionary<string, PromptVersion> _current = initial;

        public void BumpVisionTextPrompt()
        {
            var next = new Dictionary<string, PromptVersion>(_current, StringComparer.Ordinal);
            var existing = next["ocr.vision.text"];
            var template = new PromptTemplate(existing.Template.Body + "\n# Stage3-v2");
            next["ocr.vision.text"] = existing with { Version = existing.Version + 1, Hash = template.ValidateAndHash("ocr.vision.text"), Template = template };
            _current = next.ToFrozenDictionary(StringComparer.Ordinal);
        }

        public Task<FrozenDictionary<string, PromptVersion>> ReadAsync(CancellationToken ct)
            => Task.FromResult(_current);
    }
}
