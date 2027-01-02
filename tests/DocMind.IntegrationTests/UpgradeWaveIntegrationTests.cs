using System.Net;
using System.Net.Http.Json;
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
using SkiaSharp;
using ZXing;
using ZXing.Common;
using ZXing.SkiaSharp;

namespace DocMind.IntegrationTests;

public sealed class UpgradeWaveIntegrationTests
{
    [Fact]
    public void SkiaZxingVisualCodeDecoder_DecodesRealQrAndCode128Pngs_AndHandlesInvalidBytesGracefully()
    {
        var decoder = new SkiaZxingVisualCodeDecoder();

        // 1) Generate a real QR code PNG via ZXing.SkiaSharp
        var qrWriter = new BarcodeWriter
        {
            Format = BarcodeFormat.QR_CODE,
            Options = new EncodingOptions { Width = 320, Height = 320, Margin = 12 }
        };
        using var qrBmp = qrWriter.Write("https://docmind.example/verify/TURB-900X");
        var qrPng = EncodePng(qrBmp);
        var qrDecoded = decoder.Decode(qrPng);
        var qr = Assert.Single(qrDecoded);
        Assert.Equal("QR_CODE", qr.Format);
        Assert.Equal("https://docmind.example/verify/TURB-900X", qr.Value);

        // 2) Generate a real 1D CODE_128 barcode PNG
        var barWriter = new BarcodeWriter
        {
            Format = BarcodeFormat.CODE_128,
            Options = new EncodingOptions { Width = 480, Height = 160, Margin = 16 }
        };
        using var barBmp = barWriter.Write("8938505974192");
        var barPng = EncodePng(barBmp);
        var barDecoded = decoder.Decode(barPng);
        var bar = Assert.Single(barDecoded);
        Assert.Equal("CODE_128", bar.Format);
        Assert.Equal("8938505974192", bar.Value);

        // 3) Invalid bytes never throw
        Assert.Empty(decoder.Decode([0, 1, 2, 3]));
        Assert.Empty(decoder.Decode([]));
    }

    [Fact]
    public void ResolveChatFailover_CrossFamilyOpenAiGemini_AndRespectsLocalOnly()
    {
        var providers = new ProvidersOptions
        {
            OpenAI = new ProviderEntryOptions { ApiKey = "oai-test", PresetModels = ["gpt-6-luna"] },
            Gemini = new ProviderEntryOptions { ApiKey = "gem-test", PresetModels = ["gemini-2.5-flash"] }
        };

        var primaryOai = new ResolvedChatSettings("OpenAI", false, "oai-test", null, "gpt-6-luna", 128_000, 4096);
        var failoverToGemini = ResolvedChatSettings.ResolveChatFailover(new AiOptions { LocalOnly = false }, providers, primaryOai);
        Assert.NotNull(failoverToGemini);
        Assert.Equal("Gemini", failoverToGemini!.Provider);
        Assert.Equal("gemini-3.5-flash-lite", failoverToGemini.Model); // Remaps deprecated preset automatically

        var primaryGem = new ResolvedChatSettings("Gemini", false, "gem-test", null, "gemini-3.5-flash-lite", 128_000, 4096);
        var failoverToOai = ResolvedChatSettings.ResolveChatFailover(new AiOptions { LocalOnly = false }, providers, primaryGem);
        Assert.NotNull(failoverToOai);
        Assert.Equal("OpenAI", failoverToOai!.Provider);
        Assert.Equal("gpt-6-luna", failoverToOai.Model);

        // LocalOnly or Ollama must NEVER fail over to cloud
        Assert.Null(ResolvedChatSettings.ResolveChatFailover(new AiOptions { LocalOnly = true }, providers, primaryOai));
        var ollama = new ResolvedChatSettings("Ollama", false, "ollama", "http://localhost:11434/v1", "qwen2.5", 32_000, null);
        Assert.Null(ResolvedChatSettings.ResolveChatFailover(new AiOptions { LocalOnly = false }, providers, ollama));

        // Missing secondary key returns null
        var onlyOai = new ProvidersOptions { OpenAI = new ProviderEntryOptions { ApiKey = "oai-test" } };
        Assert.Null(ResolvedChatSettings.ResolveChatFailover(new AiOptions { LocalOnly = false }, onlyOai, primaryOai));
    }

    [PostgresFact]
    public async Task UnifiedPlanner_SkipsAutoTableProbeAndSerialRewriter_WhenPlannerHandlesBoth()
    {
        var tableCounter = new CountingTableQueryService();
        var rewriterCounter = new CountingQueryRewriter();
        using var factory = new EnforcedAuthWebFactory().WithWebHostBuilder(b =>
        {
            b.UseSetting("Workers:Enabled", "false");
            b.UseSetting("Rag:EnableAgentPlanner", "true");
            b.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddKeyedSingleton<IChatClient>("bounded-retry", (_, _) => new UnifiedPlanChatClient());
                services.RemoveAll<IStructuredTableQueryService>();
                services.AddSingleton<IStructuredTableQueryService>(tableCounter);
                services.RemoveAll<IQueryRewriter>();
                services.AddSingleton<IQueryRewriter>(rewriterCounter);
            });
        });

        using var scope = factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var tenantId = Guid.NewGuid();
        sp.GetRequiredService<MutableTenantContext>().Set(tenantId, null, "Recruiter", true, "user-upgrade");
        var store = sp.GetRequiredService<IDocumentStore>();

        var nb = new Notebook { TenantId = tenantId, OwnerUserId = "user-upgrade", Title = "Upgrade NB" };
        await store.SaveNotebookAsync(nb);

        // Seed an indexed XLSX document (HasTables = true) AND a PDF prose document in the same notebook.
        var xlsx = new KnowledgeDocument
        {
            TenantId = tenantId, NotebookId = nb.Id, OwnerUserId = "user-upgrade",
            FileName = "budget.xlsx", ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ContentHash = "h-xlsx", Status = DocumentStatus.Indexed, IsActive = true, IsSelected = true, ChunkCount = 1
        };
        var xRoot = new DocumentNode { Id = Guid.NewGuid(), TenantId = tenantId, NotebookId = nb.Id, DocumentId = xlsx.Id, Path = "d1", NodeType = DocumentNodeType.Document, Title = "budget.xlsx", Depth = 0, OrderIndex = 0 };
        var xTbl = new DocumentNode { Id = Guid.NewGuid(), TenantId = tenantId, NotebookId = nb.Id, DocumentId = xlsx.Id, ParentId = xRoot.Id, Path = "d1.t1", NodeType = DocumentNodeType.Table, Title = "Sheet1", Depth = 1, OrderIndex = 1 };
        xlsx.Nodes.Add(xRoot);
        xlsx.Nodes.Add(xTbl);
        xlsx.Chunks.Add(new DocumentChunk
        {
            DocumentId = xlsx.Id, NodeId = xTbl.Id, ChunkIndex = 0, Content = "Budget rows",
            SourceMetaJson = DocumentSourceMeta.Serialize(new DocumentSourceMeta(Sheet: "Sheet1", RowStart: 1, RowEnd: 2))
        });
        xlsx.Sheets.AddRange(SpreadsheetProfiles.Create(xlsx, [new ParsedSheet("Sheet1", [new(1, ["Item", "Cost_VND"]), new(2, ["A", "100"])])]));
        await store.SaveAsync(xlsx);

        var pdf = new KnowledgeDocument
        {
            TenantId = tenantId, NotebookId = nb.Id, OwnerUserId = "user-upgrade",
            FileName = "form2848.pdf", ContentType = "application/pdf",
            ContentHash = "h-pdf", Status = DocumentStatus.Indexed, IsActive = true, IsSelected = true, ChunkCount = 1,
            Chunks = [new DocumentChunk { ChunkIndex = 0, PageNumber = 1, Content = "IRS Form 2848 OMB No. 1545-0150", TokenEstimate = 10 }]
        };
        await store.SaveAsync(pdf);

        var chat = sp.GetRequiredService<RagChatService>();
        var history = new[]
        {
            new ChatTurn("user", "IRS Form 2848 dùng để làm gì?"),
            new ChatTurn("assistant", "Đây là mẫu giấy ủy quyền thuế.")
        };

        RetrievalMetrics? finalMetrics = null;
        await foreach (var ev in chat.StreamAnswerAsync(new ChatRequest(
            "Mã OMB của mẫu đó là gì?",
            NotebookId: nb.Id,
            History: history), "OpenAI"))
        {
            if (ev.Metrics is not null) finalMetrics = ev.Metrics;
        }

        Assert.Equal(0, tableCounter.Calls);
        Assert.Equal(0, rewriterCounter.Calls);
        Assert.NotNull(finalMetrics);
        Assert.Equal("Mã OMB của IRS Form 2848 là gì?", finalMetrics!.RewrittenQuery);
        Assert.Null(finalMetrics.TableQueryMs);
        Assert.Equal(0, finalMetrics.RewriteMs);
    }

    [PostgresFact]
    public async Task AdminOcrAnalyticsAndGoldenExport_ReturnsExactMetricsAndAnonymizesPii()
    {
        using var factory = new EnforcedAuthWebFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" })).StatusCode);

        var targetTenant = Guid.NewGuid();
        Guid docId;
        Guid chunkId;
        using (var scope = factory.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            sp.GetRequiredService<MutableTenantContext>().Set(targetTenant, null, "Recruiter", true, "owner-1");
            var store = sp.GetRequiredService<IDocumentStore>();
            var corrStore = sp.GetRequiredService<IOcrCorrectionStore>();
            var nb = new Notebook { TenantId = targetTenant, OwnerUserId = "owner-1", Title = "Eval NB" };
            await store.SaveNotebookAsync(nb);

            var doc = new KnowledgeDocument
            {
                TenantId = targetTenant, NotebookId = nb.Id, OwnerUserId = "owner-1",
                FileName = "invoice_2027.pdf", ContentType = "application/pdf", ContentHash = "hash-inv-2027",
                Status = DocumentStatus.Indexed, IsActive = true, IsSelected = true, ChunkCount = 1,
                OcrPipelineMode = "fullpage_v2", OcrQualityStatus = OcrQualityStatus.NeedsReview, NeedsReviewPageCount = 1,
                Chunks = [new DocumentChunk { ChunkIndex = 0, PageNumber = 1, Content = "Total: 1950000000 VND", IsOcr = true, NeedsReview = true }]
            };
            await store.SaveAsync(doc);
            docId = doc.Id;
            chunkId = doc.Chunks[0].Id;

            await corrStore.RecordCorrectionAsync(new OcrCorrection
            {
                TenantId = targetTenant,
                OwnerUserId = "owner-1",
                DocumentId = docId,
                ChunkId = chunkId,
                PageNumber = 1,
                OriginalText = "1950000000",
                CorrectedText = "1850000000",
                ErrorCategory = "digit_strikethrough",
                OcrProvider = "OpenAI",
                OcrModel = "gpt-6-luna"
            });
        }

        // 1) Analytics endpoint
        var analyticsRes = await client.GetAsync($"/api/admin/ocr-inspector/analytics?tenantId={targetTenant:D}");
        Assert.Equal(HttpStatusCode.OK, analyticsRes.StatusCode);
        var analytics = await analyticsRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, analytics.GetProperty("totalOcrDocuments").GetInt32());
        Assert.Equal(1, analytics.GetProperty("needsReviewDocuments").GetInt32());
        Assert.Equal(1, analytics.GetProperty("totalCorrections").GetInt32());
        Assert.Equal(0.1, analytics.GetProperty("averageCer").GetDouble(), precision: 4);
        Assert.Equal("fullpage_v2", analytics.GetProperty("byPipelineMode")[0].GetProperty("pipelineMode").GetString());
        Assert.Equal("digit_strikethrough", analytics.GetProperty("correctionsByCategory")[0].GetProperty("errorCategory").GetString());

        // 2) Full golden dataset export
        var goldenRes = await client.GetAsync($"/api/admin/ocr-inspector/golden-dataset?tenantId={targetTenant:D}");
        Assert.Equal(HttpStatusCode.OK, goldenRes.StatusCode);
        var golden = await goldenRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("docmind-ocr-golden-v1", golden.GetProperty("schemaVersion").GetString());
        Assert.Equal(1, golden.GetProperty("sampleCount").GetInt32());
        var sample = golden.GetProperty("samples")[0];
        Assert.Equal("invoice_2027.pdf", sample.GetProperty("fileName").GetString());
        Assert.Equal("hash-inv-2027", sample.GetProperty("contentHash").GetString());
        Assert.Equal(0.1, sample.GetProperty("characterErrorRate").GetDouble(), precision: 4);

        // 3) Anonymized golden dataset strips documentId and fileName
        var anonRes = await client.GetAsync($"/api/admin/ocr-inspector/golden-dataset?tenantId={targetTenant:D}&anonymized=true");
        Assert.Equal(HttpStatusCode.OK, anonRes.StatusCode);
        var anonSample = (await anonRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("samples")[0];
        Assert.Equal(JsonValueKind.Null, anonSample.GetProperty("documentId").ValueKind);
        Assert.Equal(JsonValueKind.Null, anonSample.GetProperty("fileName").ValueKind);
        Assert.Equal("hash-inv-2027", anonSample.GetProperty("contentHash").GetString());
    }

    private static byte[] EncodePng(SKBitmap bitmap)
    {
        using var img = SKImage.FromBitmap(bitmap);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private sealed class CountingTableQueryService : IStructuredTableQueryService
    {
        public int Calls { get; private set; }
        public Task<StructuredTableAnswer?> TryAnswerAsync(string query, RetrievalScope scope, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult<StructuredTableAnswer?>(null);
        }
    }

    private sealed class CountingQueryRewriter : IQueryRewriter
    {
        public int Calls { get; private set; }
        public Task<string> RewriteAsync(string query, IReadOnlyList<ChatTurn> history, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult("Serial rewrite should not run");
        }
    }

    private sealed class UnifiedPlanChatClient : DelegatingChatClient
    {
        public UnifiedPlanChatClient() : base(new MockChatClient()) { }

        public override Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var sys = messages.FirstOrDefault(m => m.Role == ChatRole.System)?.Text ?? string.Empty;
            if (sys.Contains("Plan evidence collection", StringComparison.OrdinalIgnoreCase))
            {
                const string json = """
                    {
                      "needs_table_query": false,
                      "standalone_query": "Mã OMB của IRS Form 2848 là gì?",
                      "steps": [
                        { "tool": "search_documents", "queries": ["OMB IRS Form 2848"] }
                      ]
                    }
                    """;
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, json)));
            }
            return base.GetResponseAsync(messages, options, cancellationToken);
        }
    }
}
