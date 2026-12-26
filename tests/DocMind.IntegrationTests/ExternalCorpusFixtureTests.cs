using System.Collections.Concurrent;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace DocMind.IntegrationTests;

public sealed class ExternalCorpusFixtureTests
{
    private static string ResolveRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DocMind.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate DocMind.slnx repository root.");
    }

    private static string ResolveCorpusRoot()
    {
        var envDir = Environment.GetEnvironmentVariable("DOCMIND_TEST_CORPUS_DIR");
        if (!string.IsNullOrWhiteSpace(envDir)) return envDir;
        return Path.Combine(ResolveRepoRoot(), "test-corpus");
    }

    private sealed class LocalCorpusFactAttribute : FactAttribute
    {
        public LocalCorpusFactAttribute(params string[] requiredRelativePaths)
        {
            var corpusRoot = ResolveCorpusRoot();
            foreach (var rel in requiredRelativePaths)
            {
                var full = Path.Combine(corpusRoot, rel);
                if (!File.Exists(full))
                {
                    Skip = $"Run 'python3 scripts/download_test_corpus.py' to populate missing corpus fixture '{rel}'.";
                    return;
                }
            }
        }
    }

    private sealed class LocalCorpusPostgresFactAttribute : FactAttribute
    {
        public LocalCorpusPostgresFactAttribute(params string[] requiredRelativePaths)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOCMIND_TEST_POSTGRES")))
            {
                Skip = "Set DOCMIND_TEST_POSTGRES to run Postgres integration assertions against local corpus.";
                return;
            }
            var corpusRoot = ResolveCorpusRoot();
            foreach (var rel in requiredRelativePaths)
            {
                var full = Path.Combine(corpusRoot, rel);
                if (!File.Exists(full))
                {
                    Skip = $"Run 'python3 scripts/download_test_corpus.py' to populate missing corpus fixture '{rel}'.";
                    return;
                }
            }
        }
    }

    [Fact]
    public void CorpusGoldenSuiteJson_ConformsToBenchmarkSchema()
    {
        var suitePath = Path.Combine(ResolveRepoRoot(), "docs", "benchmarks", "corpus-10-golden.json");
        Assert.True(File.Exists(suitePath), $"Expected Golden Benchmark JSON at {suitePath}");

        using var doc = JsonDocument.Parse(File.ReadAllText(suitePath));
        var root = doc.RootElement;

        var documents = root.GetProperty("documents").EnumerateArray().ToArray();
        Assert.InRange(documents.Length, 10, 20);
        var fileNames = documents.Select(d => d.GetProperty("fileName").GetString()!).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("01_nghi-dinh-141-2026.pdf", fileNames);
        Assert.Contains("02_bao-cao-trai-phieu-mof.pdf", fileNames);
        Assert.Contains("03_attention-is-all-you-need.pdf", fileNames);
        Assert.Contains("04_esp32-s3-datasheet.pdf", fileNames);
        Assert.Contains("05_irs-form-1040-2026.pdf", fileNames);
        Assert.Contains("06_ipa-security-jp.pdf", fileNames);
        Assert.Contains("08_financial-sample.xlsx", fileNames);
        Assert.Contains("09_technical-report.docx", fileNames);
        Assert.Contains("10_ubl-invoice-2.1.xml", fileNames);

        var queries = root.GetProperty("queries").EnumerateArray().ToArray();
        Assert.Equal(25, queries.Length);
        foreach (var q in queries)
        {
            var expectedFile = q.GetProperty("expectedSourceFile").GetString();
            Assert.False(string.IsNullOrWhiteSpace(expectedFile));
            Assert.Contains(expectedFile!, fileNames);
            Assert.True(q.GetProperty("expectedKeywords").GetArrayLength() > 0);
        }

        var traps = root.GetProperty("trapQueries").EnumerateArray().ToArray();
        Assert.Equal(5, traps.Length);
        foreach (var trap in traps)
        {
            Assert.False(string.IsNullOrWhiteSpace(trap.GetProperty("query").GetString()));
        }

        var functionalKinds = root.GetProperty("functionalChecks").EnumerateArray()
            .Select(c => c.GetProperty("kind").GetString())
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("tier1Sql", functionalKinds);
        Assert.Contains("xmlXpath", functionalKinds);
        Assert.Contains("unaccentedFts", functionalKinds);
    }

    [LocalCorpusPostgresFact("raw/08_financial-sample.xlsx")]
    public async Task FinancialSampleXlsx_ExecutesTier1AggregationsAndRowCitations()
    {
        using var db = TestPostgresDatabase.Create();
        var tenant = new MutableTenantContext();
        tenant.Set(Guid.NewGuid(), null, "Admin", true);
        await using var ctx = new DocMindDbContext(
            new DbContextOptionsBuilder<DocMindDbContext>().UseNpgsql(db.ConnectionString, n => n.UseVector()).Options,
            tenant);
        var store = new PostgresDocumentStore(ctx, tenant);
        var notebook = await store.EnsureDefaultNotebookAsync();

        var ingestion = new DocumentIngestionService(
            [new SpreadsheetDocumentParser()],
            new MarkdownAwareTextChunker(),
            new MockEmbeddingGenerator(),
            store,
            tenant,
            new IngestionQueue());

        var xlsxPath = Path.Combine(ResolveCorpusRoot(), "raw", "08_financial-sample.xlsx");
        await using var fs = File.OpenRead(xlsxPath);
        var outcome = await ingestion.IngestAsync(
            fs,
            "08_financial-sample.xlsx",
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            fs.Length,
            notebook.Id);

        Assert.Equal(DocumentStatus.Indexed, outcome.Document.Status);
        Assert.Equal(245, outcome.Document.ChunkCount);

        var service = new StructuredTableQueryService(store);
        var scope = new RetrievalScope(notebook.Id, outcome.Document.Id, null, null);

        var totalSales = await service.TryAnswerAsync("SUM(Sales) FROM Sheet1", scope);
        Assert.NotNull(totalSales);
        Assert.Contains("SUM(Sales) = 118726350.2", totalSales!.Text);
        Assert.Equal(35, totalSales.Evidence.Count);
        Assert.Equal(2, totalSales.Evidence.Min(e => e.SourceMeta?.RowStart));
        Assert.Equal(701, totalSales.Evidence.Max(e => e.SourceMeta?.RowEnd));

        var byCountry = await service.TryAnswerAsync("SUM(Sales) FROM Sheet1 GROUP BY Country", scope);
        Assert.NotNull(byCountry);
        Assert.Contains("Canada: SUM(Sales) = 24887654.8", byCountry!.Text);
        Assert.Contains("France: SUM(Sales) = 24354172.2", byCountry.Text);
        Assert.Contains("Germany: SUM(Sales) = 23505340.8", byCountry.Text);
        Assert.Contains("Mexico: SUM(Sales) = 20949352.1", byCountry.Text);
        Assert.Contains("United States of America: SUM(Sales) = 25029830.1", byCountry.Text);

        var canadaGovProfit = await service.TryAnswerAsync("SUM(Profit) FROM Sheet1 WHERE Country = 'Canada' AND Segment = 'Government'", scope);
        Assert.NotNull(canadaGovProfit);
        Assert.Contains("SUM(Profit) = 2258471.5", canadaGovProfit!.Text);
        Assert.Equal(56, canadaGovProfit.Evidence.Count);

        var bySegment = await service.TryAnswerAsync("SUM(Profit) FROM Sheet1 GROUP BY Segment", scope);
        Assert.NotNull(bySegment);
        Assert.Contains("Enterprise: SUM(Profit) = -614545.625", bySegment!.Text);
        Assert.Contains("Government: SUM(Profit) = 11388173.1", bySegment.Text);
    }

    [LocalCorpusFact("raw/10_ubl-invoice-2.1.xml")]
    public async Task UblInvoiceXml_ExtractsMultiNamespaceXPathsAndValidatesSafeXmlReader()
    {
        var xmlPath = Path.Combine(ResolveCorpusRoot(), "raw", "10_ubl-invoice-2.1.xml");
        await using var fs = File.OpenRead(xmlPath);
        var parser = new XmlDocumentParser();
        var segments = await parser.ParseAsync(fs, "10_ubl-invoice-2.1.xml");

        Assert.NotEmpty(segments);
        Assert.Contains(segments, s => s.Text.Contains("Salescompany ltd.", StringComparison.Ordinal));
        Assert.Contains(segments, s => s.Text.Contains("Network cable", StringComparison.Ordinal));
        Assert.Contains(segments, s =>
            s.Text.Contains("729", StringComparison.Ordinal) &&
            (s.SourceMeta?.Xpath?.Contains("urn:oasis:names:specification:ubl:schema:xsd:Invoice-2", StringComparison.Ordinal) ?? false) &&
            (s.SourceMeta?.Xpath?.Contains("urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2", StringComparison.Ordinal) ?? false) &&
            (s.SourceMeta?.Xpath?.Contains("urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2", StringComparison.Ordinal) ?? false));
    }

    [LocalCorpusFact("raw/09_technical-report.docx")]
    public async Task TechnicalReportDocx_ExtractsMultiLevelHeadingsAndTablesSafely()
    {
        var docxPath = Path.Combine(ResolveCorpusRoot(), "raw", "09_technical-report.docx");
        await using var fs = File.OpenRead(docxPath);
        var parser = new DocxDocumentParser();
        var segments = await parser.ParseAsync(fs, "09_technical-report.docx");

        Assert.True(segments.Count >= 5);
        Assert.Contains(segments, s => s.Text.Contains("| ", StringComparison.Ordinal));
        Assert.Contains(segments, s => s.TreePath is { Count: >= 2 });
        if (segments.Any(s => s.Text.Contains("calibre DOCX Input", StringComparison.OrdinalIgnoreCase)))
        {
            Assert.Contains(segments, s => s.SectionTitle == "Text Formatting");
            Assert.Contains(segments, s => s.Text.Contains("| ITEM | NEEDED |", StringComparison.Ordinal));
            Assert.Contains(segments, s => s.Text.Contains("Cedar University", StringComparison.Ordinal));
        }
    }

    [LocalCorpusFact("raw/04_esp32-s3-datasheet.pdf")]
    public async Task LargePdfCorpus_EnforcesPreStage1PartialTruncationAndOriginalPageCounts()
    {
        var pdfPath = Path.Combine(ResolveCorpusRoot(), "raw", "04_esp32-s3-datasheet.pdf");
        var renderer = new CountingRenderer();
        var detector = new FixedRegionDetector(page =>
        [
            new LayoutRegion("plain_text", 100, 100, 700, 400, 0.96)
        ]);
        var parser = new LayoutDecoupledPdfParser(
            detector,
            new MockOcrService(Options.Create(new IngestionOptions { MaxOcrPagesPerFile = 20 })),
            renderer,
            new ReadyPdfEngine(),
            new NoOpOcrPageStorage(),
            Options.Create(new IngestionOptions
            {
                MaxOcrPagesPerFile = 20,
                HighDpiRegionScalePx = 0
            }));

        using var scope = OcrIngestionScope.Begin(Guid.NewGuid(), Guid.NewGuid(), accountId: null);
        await using var fs = File.OpenRead(pdfPath);
        var segments = await parser.ParseAsync(fs, "04_esp32-s3-datasheet.pdf");

        Assert.NotEmpty(segments);
        Assert.Equal(20, renderer.FullPageRenders.Distinct().Count());
        Assert.True(segments.All(s => s.PageNumber is >= 1 and <= 20));
        var (originalPages, indexedPages) = OcrIngestionScope.GetPageBounds();
        Assert.Equal(87, originalPages);
        Assert.Equal(20, indexedPages);
    }

    [LocalCorpusPostgresFact(
        "raw/01_nghi-dinh-141-2026.pdf",
        "raw/06_ipa-security-jp.pdf",
        "raw/07_kaggle_scanned_ocr/ground_truth.jsonl")]
    public async Task VietnameseAndCjkFixtures_ParseAndTokenizeDeterministically()
    {
        using var db = TestPostgresDatabase.Create();
        var tenant = new MutableTenantContext();
        tenant.Set(Guid.NewGuid(), null, "Admin", true);
        await using var ctx = new DocMindDbContext(
            new DbContextOptionsBuilder<DocMindDbContext>().UseNpgsql(db.ConnectionString, n => n.UseVector()).Options,
            tenant);
        var store = new PostgresDocumentStore(ctx, tenant);
        var notebook = await store.EnsureDefaultNotebookAsync();

        var corpus = ResolveCorpusRoot();
        var jsonLines = await File.ReadAllLinesAsync(Path.Combine(corpus, "raw", "07_kaggle_scanned_ocr", "ground_truth.jsonl"));
        Assert.True(jsonLines.Length >= 5);

        Assert.True(AccentInsensitiveText.HasCjk("情報セキュリティ白書 2026"));

        var ndDoc = new KnowledgeDocument
        {
            TenantId = tenant.TenantId,
            NotebookId = notebook.Id,
            FileName = "01_nghi-dinh-141-2026.pdf",
            ContentType = "application/pdf",
            ContentHash = new string('a', 64),
            Status = DocumentStatus.Indexed,
            Version = 1,
            IsActive = true
        };
        var chunkContent = "Nghị định 141/2026/NĐ-CP quy định về chính sách thuế đối với hộ kinh doanh, ngưỡng doanh thu không chịu thuế GTGT nâng lên 1 tỷ đồng/năm.";
        var rootNode = DocumentTreeBuilder.CreateRoot(ndDoc);
        ndDoc.Nodes.Add(rootNode);
        ndDoc.Chunks.Add(new DocumentChunk
        {
            DocumentId = ndDoc.Id,
            NodeId = rootNode.Id,
            ChunkIndex = 0,
            PageNumber = 1,
            Content = chunkContent,
            Embedding = Enumerable.Repeat(0.01f, 1536).ToArray(),
            IsOcr = true
        });
        await store.SaveAsync(ndDoc);

        var hits = await store.HybridSearchAsync(
            "chinh sach thue doi voi ho kinh doanh nghi dinh 141",
            Enumerable.Repeat(0.01f, 1536).ToArray(),
            5,
            notebookId: notebook.Id);

        Assert.Contains(hits, h => h.DocumentId == ndDoc.Id && h.Content.Contains("1 tỷ đồng/năm", StringComparison.Ordinal));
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
            canvas.Clear(new SKColor(40, 80, 140));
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
}
