using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Parsing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace DocMind.IntegrationTests;

public sealed class OcrPageCapSyncTests
{
    [PostgresFact]
    public async Task FiftyPagePdf_EnforcesAndExposesSystemAccountAndEffectiveOcrCaps_ForUnset20And40()
    {
        var fakeVision = new FuncChatClient(_ =>
            """{"markdown":"Indexed page excerpt for N1.2 verification.","confidence":0.95}""");

        using var root = new EnforcedAuthWebFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Ingestion:MaxOcrPagesPerFile", "30");
            builder.UseSetting("Ingestion:MaxOcrPagesPerDay", "200");
            builder.UseSetting("Ingestion:MaxOcrCallsPerDay", "500");
            builder.UseSetting("Ingestion:DefaultMaxTotalOcrPagesPerAccount", "200");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IDocumentParser>();
                services.AddSingleton<IDocumentParser, MarkdownAndTextParser>();
                services.AddSingleton<IPdfPageRenderer>(new CountingRenderer());
                services.AddSingleton<ILayoutDetector>(new FixedRegionDetector());
                services.AddSingleton<IDocumentParser>(sp => new LayoutDecoupledPdfParser(
                    sp.GetRequiredService<ILayoutDetector>(),
                    new VisionLlmOcrService(
                        fakeVision,
                        sp.GetRequiredService<IServiceScopeFactory>(),
                        sp.GetRequiredService<IOptions<AiOptions>>(),
                        sp.GetRequiredService<IOptions<AuthOptions>>(),
                        sp.GetRequiredService<IOptions<IngestionOptions>>(),
                        TimeProvider.System,
                        settingsProvider: sp.GetService<ISystemSettingsProvider>()),
                    sp.GetRequiredService<IPdfPageRenderer>(),
                    sp.GetRequiredService<PdfEngineReadiness>(),
                    sp.GetRequiredService<IOcrPageStorage>(),
                    sp.GetRequiredService<IOptions<IngestionOptions>>(),
                    settingsProvider: sp.GetService<ISystemSettingsProvider>(),
                    aiOptions: sp.GetRequiredService<IOptions<AiOptions>>(),
                    scopeFactory: sp.GetRequiredService<IServiceScopeFactory>()));
            });
        });

        using var admin = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        Assert.Equal(HttpStatusCode.OK,
            (await admin.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" })).StatusCode);

        var cases = new (string Email, int? AccountCap, int ExpectedEffective)[]
        {
            ("cap-unset@example.com", null, 30),
            ("cap-20@example.com", 20, 20),
            ("cap-40@example.com", 40, 30),
        };

        foreach (var (email, accountCap, _) in cases)
        {
            var createRes = await admin.PostAsJsonAsync("/api/admin/accounts", new
            {
                label = $"Cap Test {email}",
                email,
                password = "Password123!",
                maxDocuments = 5,
                maxRequestsPerDay = 50,
                maxOcrPagesPerFile = accountCap,
                maxOcrPagesPerDay = 200,
                maxTotalOcrPages = 200,
                seedSampleDocs = false
            });
            Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        }

        // 1. Admin account listing exposes system, account (nullable), and effective page caps distinctly.
        var listedAccounts = await admin.GetFromJsonAsync<JsonElement[]>("/api/admin/accounts");
        Assert.NotNull(listedAccounts);
        foreach (var (email, accountCap, expectedEffective) in cases)
        {
            var row = Assert.Single(listedAccounts!, a => a.GetProperty("email").GetString() == email);
            Assert.True(row.TryGetProperty("systemMaxOcrPagesPerFile", out var sysProp),
                "GET /api/admin/accounts must expose systemMaxOcrPagesPerFile.");
            Assert.Equal(30, sysProp.GetInt32());
            Assert.True(row.TryGetProperty("effectiveMaxOcrPagesPerFile", out var effProp),
                "GET /api/admin/accounts must expose effectiveMaxOcrPagesPerFile.");
            Assert.Equal(expectedEffective, effProp.GetInt32());

            var acctProp = row.GetProperty("maxOcrPagesPerFile");
            if (accountCap is null)
                Assert.Equal(JsonValueKind.Null, acctProp.ValueKind);
            else
                Assert.Equal(accountCap.Value, acctProp.GetInt32());
        }

        // 2. /api/auth/me exposes system, account (nullable), and effective cap; 50-page PDF indexes 30/20/30 pages.
        var fiftyPagePdf = CreateMultiPagePdf(50);
        foreach (var (email, accountCap, expectedEffective) in cases)
        {
            using var client = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
            Assert.Equal(HttpStatusCode.OK,
                (await client.PostAsJsonAsync("/api/auth/login", new { email, password = "Password123!" })).StatusCode);

            var me = await client.GetFromJsonAsync<JsonElement>("/api/auth/me");
            var quota = me.GetProperty("quota");
            Assert.Equal(expectedEffective, quota.GetProperty("maxOcrPagesPerFile").GetInt32());
            Assert.True(quota.TryGetProperty("systemMaxOcrPagesPerFile", out var meSysProp),
                "GET /api/auth/me quota must expose systemMaxOcrPagesPerFile.");
            Assert.Equal(30, meSysProp.GetInt32());
            Assert.True(quota.TryGetProperty("accountMaxOcrPagesPerFile", out var meAcctProp),
                "GET /api/auth/me quota must expose accountMaxOcrPagesPerFile.");
            if (accountCap is null)
                Assert.Equal(JsonValueKind.Null, meAcctProp.ValueKind);
            else
                Assert.Equal(accountCap.Value, meAcctProp.GetInt32());

            using var form = new MultipartFormDataContent();
            using var content = new ByteArrayContent(fiftyPagePdf);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form.Add(content, "file", $"fifty-pages-{expectedEffective}.pdf");
            var uploadRes = await client.PostAsync("/api/documents", form);
            Assert.Equal(HttpStatusCode.Accepted, uploadRes.StatusCode);
            var uploadJson = await uploadRes.Content.ReadFromJsonAsync<JsonElement>();
            var docId = uploadJson.GetProperty("id").GetGuid();
            var jobId = uploadJson.GetProperty("jobId").GetGuid();

            var job = await WaitForJobReadyAsync(client, jobId);
            Assert.Equal("Ready", job.GetProperty("status").GetString());

            var docs = await client.GetFromJsonAsync<JsonElement[]>("/api/documents");
            var doc = Assert.Single(docs!, d => d.GetProperty("id").GetGuid() == docId);
            Assert.Equal(50, doc.GetProperty("originalPageCount").GetInt32());
            Assert.Equal(expectedEffective, doc.GetProperty("indexedPageCount").GetInt32());

            var chatRes = await client.PostAsJsonAsync("/api/chat/stream",
                new ChatRequest("What is on page 45?", DocumentIds: [docId]));
            var streamText = await chatRes.EnsureSuccessStatusCode().Content.ReadAsStringAsync();
            Assert.Contains("\"truncatedSources\"", streamText);
            Assert.Contains($"\"indexedPageCount\":{expectedEffective}", streamText);
            Assert.Contains("\"originalPageCount\":50", streamText);
        }
    }

    private static async Task<JsonElement> WaitForJobReadyAsync(HttpClient client, Guid jobId)
    {
        for (var i = 0; i < 120; i++)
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

    private sealed class CountingRenderer : IPdfPageRenderer
    {
        public Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
            (int X, int Y, int Width, int Height)? crop = null)
            => RenderPageAsync(directory, source, page, ct, crop, scalePxOverride: null);

        public Task<OcrPageImageData> RenderPageAsync(string directory, string source, int page, CancellationToken ct,
            (int X, int Y, int Width, int Height)? crop, int? scalePxOverride)
        {
            using var bitmap = new SKBitmap(200, 200);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(new SKColor((byte)((page * 7) % 255), 80, 140));
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return Task.FromResult(new OcrPageImageData(encoded.ToArray(), "image/png", new DocumentSourceMeta(Page: page)));
        }
    }

    private sealed class FixedRegionDetector : ILayoutDetector
    {
        public string? UnavailableReason => null;
        public Task<IReadOnlyList<LayoutRegion>> DetectAsync(byte[] pagePng, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<LayoutRegion>>([new LayoutRegion("plain_text", 10, 10, 180, 70, 0.96)]);
    }

    private sealed class FuncChatClient(Func<ChatMessage[], string> respond) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, respond(messages.ToArray()))));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, (await GetResponseAsync(messages, options, cancellationToken)).Text);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
