using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Parsing;
using DocMind.Infrastructure.Persistence;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Word = DocumentFormat.OpenXml.Wordprocessing;
using Excel = DocumentFormat.OpenXml.Spreadsheet;

namespace DocMind.IntegrationTests;

public sealed class Wave4HardeningTests
{
    [PostgresFact]
    public async Task EvalEndpoints_EnforceSingleFlight409_KeepGetOpen_AndStreamFullPipelineWithRelevancy()
    {
        using var root = new DocMindWebFactory();
        using var client = root.CreateClient();

        // Seed 1 document so FullPipeline evaluation has content to evaluate
        using (var scope = root.Services.CreateAsyncScope())
        {
            var ingestion = scope.ServiceProvider.GetRequiredService<DocumentIngestionService>();
            var bytes = Encoding.UTF8.GetBytes("# Remote Work Policy\n\nCore collaboration hours are 10:00 to 15:00 UTC.");
            await ingestion.IngestAsync(new MemoryStream(bytes), "handbook.md", "text/markdown", bytes.Length);
        }

        // Hold the singleton EvalExecutionGate -> POST /api/eval/run & /api/eval/run/stream must return 409; GET /api/eval/runs stays 200.
        var gate = root.Services.GetRequiredService<EvalExecutionGate>();
        Assert.True(gate.TryEnter());
        try
        {
            var run409 = await client.PostAsJsonAsync("/api/eval/run", Array.Empty<EvalQuery>());
            Assert.Equal(HttpStatusCode.Conflict, run409.StatusCode);

            var stream409 = await client.PostAsJsonAsync("/api/eval/run/stream", Array.Empty<EvalQuery>());
            Assert.Equal(HttpStatusCode.Conflict, stream409.StatusCode);

            var list200 = await client.GetAsync("/api/eval/runs");
            Assert.Equal(HttpStatusCode.OK, list200.StatusCode);
        }
        finally
        {
            gate.Release();
        }

        // Now stream FullPipeline with 2 queries (1 answerable + 1 trap query)
        var queries = new[]
        {
            new EvalQuery("What are the core collaboration hours?", "handbook.md", ["10:00", "15:00"], ExpectRefusal: false),
            new EvalQuery("What is the Mars colony tax rate?", "none.md", [], ExpectRefusal: true)
        };
        using var streamRes = await client.PostAsJsonAsync("/api/eval/run/stream?pipeline=FullPipeline&topK=3", queries);
        Assert.Equal(HttpStatusCode.OK, streamRes.StatusCode);
        Assert.Equal("text/event-stream", streamRes.Content.Headers.ContentType?.MediaType);

        var body = await streamRes.Content.ReadAsStringAsync();
        var events = body.Split('\n')
            .Where(l => l.StartsWith("data:", StringComparison.Ordinal))
            .Select(l => JsonSerializer.Deserialize<JsonElement>(l[5..]))
            .ToArray();

        Assert.Equal(2, events.Count(e => e.GetProperty("type").GetString() == "progress"));
        var done = Assert.Single(events, e => e.GetProperty("type").GetString() == "done");
        var report = done.GetProperty("report");
        Assert.Equal("FullPipeline", report.GetProperty("pipeline").GetString());
        Assert.Equal(2, report.GetProperty("totalQueries").GetInt32());
        Assert.True(report.TryGetProperty("answerRelevancy", out var rel) && rel.ValueKind == JsonValueKind.Number);
        var firstCase = report.GetProperty("cases")[0];
        Assert.False(string.IsNullOrWhiteSpace(firstCase.GetProperty("tier").GetString()));
    }

    [Fact]
    public async Task GroundingJudge_AnswerRelevancy_HandlesTrapVsAnswerableRefusals()
    {
        var prompts = new PromptSession(
            FixedPromptSource.FromSeed(), NullLogger<PromptSession>.Instance, "Mock", "Mock");
        using var chat = new MockChatClient();
        var judge = new GroundingJudge(chat, NullLogger<GroundingJudge>.Instance, useMock: true, prompts);

        var trapRefused = await judge.JudgeAnswerRelevancyAsync(
            "What is the CEO salary?",
            "I could not find relevant information with sufficient confidence in the selected sources.",
            expectRefusal: true);
        var answerableRefused = await judge.JudgeAnswerRelevancyAsync(
            "What are the core hours?",
            "I could not find relevant information with sufficient confidence in the selected sources.",
            expectRefusal: false);
        var answerableGood = await judge.JudgeAnswerRelevancyAsync(
            "What are the core collaboration hours?",
            "The core collaboration hours are 10:00 to 15:00.",
            expectRefusal: false);

        Assert.Equal(1.0, trapRefused);
        Assert.Equal(0.0, answerableRefused);
        Assert.True(answerableGood >= 0.9);
    }

    [Fact]
    public async Task V4Review_GroundingJudge_RecognizesNaturalVietnameseFullContextRefusal()
    {
        var prompts = new PromptSession(
            FixedPromptSource.FromSeed(), NullLogger<PromptSession>.Instance, "Mock", "Mock");
        using var chat = new MockChatClient();
        var judge = new GroundingJudge(chat, NullLogger<GroundingJudge>.Instance, useMock: true, prompts);
        var evidence = new[]
        {
            new RetrievalResult(Guid.NewGuid(), Guid.NewGuid(), "wind.pdf", 0, "Turbine gearbox TURB-900X 125,000 EUR.", null, 1, 0.9, 0.8, 0.85)
        };

        var eval = await judge.JudgeDetailedAsync(
            "Mức trợ giá xuất khẩu cà phê Robusta sang Brazil năm 2030 là bao nhiêu?",
            "Trong các tài liệu được cung cấp không có thông tin về mức trợ giá xuất khẩu cà phê Robusta sang Brazil năm 2030.",
            evidence);
        var relevancy = await judge.JudgeAnswerRelevancyAsync(
            "Mức trợ giá xuất khẩu cà phê Robusta sang Brazil năm 2030 là bao nhiêu?",
            "Trong các tài liệu được cung cấp không có thông tin về mức trợ giá xuất khẩu cà phê Robusta sang Brazil năm 2030.",
            expectRefusal: true);

        Assert.Equal(GroundingStatuses.Refusal, eval.Status);
        Assert.Equal(1.0, relevancy);
    }

    [PostgresFact]
    public async Task CjkLexicalBigramFallback_RecoversUnspacedCompoundQueryWhenLiteralMisses()
    {
        using var root = new DocMindWebFactory();
        using var scope = root.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var notebook = await store.EnsureDefaultNotebookAsync();

        var doc = new KnowledgeDocument
        {
            TenantId = notebook.TenantId,
            NotebookId = notebook.Id,
            FileName = "jp-contract.md",
            ContentType = "text/markdown",
            ContentHash = "jp-contract-hash",
            Status = DocumentStatus.Indexed,
            ChunkCount = 1
        };
        var rootNode = DocumentTreeBuilder.CreateRoot(doc);
        doc.Nodes.Add(rootNode);
        doc.Chunks.Add(new DocumentChunk
        {
            DocumentId = doc.Id,
            ChunkIndex = 0,
            NodeId = rootNode.Id,
            Content = "本契約の標準価格表は2026年に適用されます。"
        });
        await store.SaveAsync(doc);

        // Literal ILIKE for "%契約価格%" misses because "の標準" sits between 契約 and 価格;
        // CJK bigram fallback ("契約", "価格") must recover jp-contract.md!
        var hits = await store.HybridSearchAsync("契約価格", new float[1536], 5, notebookId: notebook.Id);
        var hit = Assert.Single(hits);
        Assert.Equal(doc.Id, hit.DocumentId);
        Assert.True(hit.LexicalScore > 0 && hit.LexicalScore < 1.0);
    }

    [Fact]
    public async Task LocalOnlyPolicy_FailsClosedOnCloudOrEmptyBaseUrl_AndAllowsLocalPrivateEndpoints()
    {
        Assert.False(LocalEndpointGuard.IsAllowedLocalUri(null));
        Assert.False(LocalEndpointGuard.IsAllowedLocalUri(""));
        Assert.False(LocalEndpointGuard.IsAllowedLocalUri("https://api.openai.com/v1"));
        Assert.False(LocalEndpointGuard.IsAllowedLocalUri("https://generativelanguage.googleapis.com/v1beta/openai/"));
        Assert.False(LocalEndpointGuard.IsAllowedLocalUri("https://s3.amazonaws.com"));
        Assert.True(LocalEndpointGuard.IsAllowedLocalUri("http://localhost:11434/v1"));
        Assert.True(LocalEndpointGuard.IsAllowedLocalUri("http://127.0.0.1:8081/rerank"));
        Assert.True(LocalEndpointGuard.IsAllowedLocalUri("http://192.168.1.25:11434/v1"));
        Assert.True(LocalEndpointGuard.IsAllowedLocalUri("http://ollama:11434/v1"));
        Assert.True(LocalEndpointGuard.IsAllowedLocalUri("http://minio:9000"));

        var cloudOpenAiCfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ai:LocalOnly"] = "true",
            ["Ai:Provider"] = "OpenAI",
            ["Ai:ApiKey"] = "sk-test-cloud",
            ["Ai:BaseUrl"] = ""
        }).Build();
        Assert.Throws<InvalidOperationException>(() => Program.ValidateLocalOnlyPolicy(cloudOpenAiCfg));

        var cloudRerankCfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ai:LocalOnly"] = "true",
            ["Ai:Provider"] = "Mock",
            ["Rerank:Endpoint"] = "https://api.cohere.com/v1/rerank"
        }).Build();
        Assert.Throws<InvalidOperationException>(() => Program.ValidateLocalOnlyPolicy(cloudRerankCfg));

        var cloudS3Cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ai:LocalOnly"] = "true",
            ["Ai:Provider"] = "Mock",
            ["Storage:Provider"] = "S3",
            ["Storage:Bucket"] = "my-bucket",
            ["Storage:ServiceUrl"] = ""
        }).Build();
        Assert.Throws<InvalidOperationException>(() => Program.ValidateLocalOnlyPolicy(cloudS3Cfg));

        var localValidCfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ai:LocalOnly"] = "true",
            ["Ai:Provider"] = "Ollama",
            ["Ai:ApiKey"] = "ollama",
            ["Ai:BaseUrl"] = "http://localhost:11434/v1",
            ["Embedding:Provider"] = "Ollama",
            ["Embedding:ApiKey"] = "ollama",
            ["Embedding:BaseUrl"] = "http://localhost:11434/v1",
            ["Rerank:Endpoint"] = "http://127.0.0.1:8081/rerank",
            ["Storage:Provider"] = "S3",
            ["Storage:Bucket"] = "local-bucket",
            ["Storage:ServiceUrl"] = "http://minio:9000"
        }).Build();
        Program.ValidateLocalOnlyPolicy(localValidCfg);

        // Catalog must mark cloud OpenAI/Gemini unconfigured under LocalOnly=true even when API keys exist.
        var catalog = new AiProviderCatalog(
            Options.Create(new AiOptions { LocalOnly = true, Provider = "Ollama" }),
            Options.Create(new ChatModelOptions()),
            Options.Create(new EmbeddingOptions()),
            Options.Create(new ProvidersOptions
            {
                OpenAI = new ProviderEntryOptions { ApiKey = "sk-cloud" },
                Gemini = new ProviderEntryOptions { ApiKey = "gm-cloud", BaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai/" }
            }));
        var caps = await catalog.GetCapabilitiesAsync();
        Assert.False(caps.Providers.Single(p => p.Provider == "OpenAI").Configured);
        Assert.False(caps.Providers.Single(p => p.Provider == "Gemini").Configured);
        Assert.True(caps.Providers.Single(p => p.Provider == "Ollama").Configured);
    }

    [Fact]
    public async Task DocxAndXlsx_ConvertTcvn3AndVniByFontMetadata_WithZeroFalsePositivesOnUnicode()
    {
        // 1. DOCX with 3 runs: .VnTime (TCVN3), VNI-Times (VNI), Times New Roman (Unicode/symbols)
        await using var docxStream = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(docxStream, WordprocessingDocumentType.Document, true))
        {
            var main = doc.AddMainDocumentPart();
            var body = new Word.Body();

            var p1 = new Word.Paragraph(
                new Word.Run(
                    new Word.RunProperties(new Word.RunFonts { Ascii = ".VnTime", HighAnsi = ".VnTime" }),
                    new Word.Text("Céng hßa x· héi chñ nghÜa ViÖt Nam")));
            var p2 = new Word.Paragraph(
                new Word.Run(
                    new Word.RunProperties(new Word.RunFonts { Ascii = "VNI-Times", HighAnsi = "VNI-Times" }),
                    new Word.Text("Hôïp ñoàng lao ñoäng")));
            var p3 = new Word.Paragraph(
                new Word.Run(
                    new Word.RunProperties(new Word.RunFonts { Ascii = "Times New Roman", HighAnsi = "Times New Roman" }),
                    new Word.Text("© 2026 Acme® — 50 µm × 10 mm · Résumé")));

            body.Append(p1, p2, p3);
            main.Document = new Word.Document(body);
            main.Document.Save();
        }
        docxStream.Position = 0;

        var docxParser = new DocxDocumentParser();
        var docxSegments = await docxParser.ParseAsync(docxStream, "legacy-vi.docx");
        var docxText = string.Join("\n", docxSegments.Select(s => s.Text));
        Assert.Contains("Cộng hòa xã hội chủ nghĩa Việt Nam", docxText);
        Assert.Contains("Hợp đồng lao động", docxText);
        Assert.Contains("© 2026 Acme® — 50 µm × 10 mm · Résumé", docxText);

        // 2. XLSX with Stylesheet fonts: font 0 = Calibri (Unicode), font 1 = .VnArial (TCVN3)
        await using var xlsxStream = new MemoryStream();
        using (var xl = SpreadsheetDocument.Create(xlsxStream, SpreadsheetDocumentType.Workbook, true))
        {
            var wb = xl.AddWorkbookPart();
            wb.Workbook = new Excel.Workbook();

            var styles = wb.AddNewPart<WorkbookStylesPart>();
            styles.Stylesheet = new Excel.Stylesheet(
                new Excel.Fonts(
                    new Excel.Font(new Excel.FontName { Val = "Calibri" }),
                    new Excel.Font(new Excel.FontName { Val = ".VnArial" })),
                new Excel.Fills(new Excel.Fill()),
                new Excel.Borders(new Excel.Border()),
                new Excel.CellFormats(
                    new Excel.CellFormat { FontId = 0 },
                    new Excel.CellFormat { FontId = 1 }));
            styles.Stylesheet.Save();

            var wsPart = wb.AddNewPart<WorksheetPart>();
            wsPart.Worksheet = new Excel.Worksheet(
                new Excel.SheetData(
                    new Excel.Row(
                        new Excel.Cell { CellReference = "A1", DataType = Excel.CellValues.String, StyleIndex = 0, CellValue = new Excel.CellValue("Label") },
                        new Excel.Cell { CellReference = "B1", DataType = Excel.CellValues.String, StyleIndex = 0, CellValue = new Excel.CellValue("Value") })
                    { RowIndex = 1 },
                    new Excel.Row(
                        new Excel.Cell { CellReference = "A2", DataType = Excel.CellValues.String, StyleIndex = 1, CellValue = new Excel.CellValue("TiÕng ViÖt") },
                        new Excel.Cell { CellReference = "B2", DataType = Excel.CellValues.String, StyleIndex = 0, CellValue = new Excel.CellValue("© 2026 Acme® 50 µm × 10") })
                    { RowIndex = 2 }));
            wsPart.Worksheet.Save();

            var sheets = wb.Workbook.AppendChild(new Excel.Sheets());
            sheets.Append(new Excel.Sheet { Id = wb.GetIdOfPart(wsPart), SheetId = 1, Name = "Sheet1" });
            wb.Workbook.Save();
        }
        xlsxStream.Position = 0;

        var xlsxParser = new SpreadsheetDocumentParser();
        var parsedXlsx = await xlsxParser.ParseSpreadsheetAsync(xlsxStream, "legacy-vi.xlsx");
        var dataRow = parsedXlsx.Sheets.Single().Rows[1];
        Assert.Equal("Tiếng Việt", dataRow.Cells[0]);
        Assert.Equal("© 2026 Acme® 50 µm × 10", dataRow.Cells[1]);
    }

    [PostgresFact]
    public async Task ChatStream_StandaloneGreeting_ReturnsInstantStaticReplyWithZeroCitations()
    {
        using var root = new DocMindWebFactory();
        using var client = root.CreateClient();

        using var res = await client.PostAsJsonAsync("/api/chat/stream", new ChatRequest("Xin chào!"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var raw = await res.Content.ReadAsStringAsync();
        var events = raw.Split('\n')
            .Where(l => l.StartsWith("data:", StringComparison.Ordinal))
            .Select(l => JsonSerializer.Deserialize<JsonElement>(l[5..]))
            .ToArray();

        var citEvent = Assert.Single(events, e => e.GetProperty("type").GetString() == "citations");
        Assert.Empty(citEvent.GetProperty("citations").EnumerateArray());
        var tokenEvent = Assert.Single(events, e => e.GetProperty("type").GetString() == "token");
        Assert.Contains("Chào bạn", tokenEvent.GetProperty("delta").GetString());
    }
}
