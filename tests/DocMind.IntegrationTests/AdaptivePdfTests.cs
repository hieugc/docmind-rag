using System.Buffers.Binary;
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
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DocMind.IntegrationTests;

public sealed class AdaptivePdfTests
{
    private const string Native = "The native text layer on page one stays available as evidence.";
    private const string Hybrid = "Native context for the diagram on page two stays available.";
    private const string Hidden = "Stale hidden layer";

    private static PdfDocumentParser LayoutParser(IOcrService ocr) => new(ocr, options: Options.Create(
        new IngestionOptions()));

    private static string Line(int x, int y, string text) => $"BT /F1 10 Tf {x} {y} Td ({text}) Tj ET\n";
    private const string Scan = "q 400 0 0 400 0 0 cm /Im0 Do Q\n";

    [Fact]
    public async Task LayoutRebuildKeepsThePageOfRepeatedEvidenceAfterAnEdit()
    {
        using var factory = new DocMindWebFactory();
        using var scope = factory.Services.CreateScope();
        var ingestion = scope.ServiceProvider.GetRequiredService<DocumentIngestionService>();
        var trees = scope.ServiceProvider.GetRequiredService<IDocumentTreeStore>();
        var bytes = CreatePdf(new(Native, ""), new(Native, ""));
        var doc = (await ingestion.IngestAsync(new MemoryStream(bytes), "similar.pdf", "application/pdf", bytes.Length)).Document;
        var tree = (await trees.GetTreeAsync(doc.Id))!;
        Assert.NotNull(await ingestion.ReindexChunkAsync(tree.Chunks.Single(c => c.PageNumber == 1).Id, "Edited", true));
        var snapshot = (await trees.GetTreeAsync(doc.Id))!;
        var rebuilt = (await ingestion.BuildReconstructedTreeAsync(snapshot, new MemoryStream(bytes)))!;
        Assert.All(rebuilt.Chunks, c => Assert.Equal(c.PageNumber, DocumentSourceMeta.Deserialize(c.SourceMetaJson)?.Page));
    }

    [Fact]
    public async Task LayoutReOcrKeepsNativeIdAndUsesTheStoredNormalizationPolicy()
    {
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddSingleton<IOcrService>(new WrappedOcr())));
        using var scope = factory.Services.CreateScope();
        var ingestion = scope.ServiceProvider.GetRequiredService<DocumentIngestionService>();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var bytes = CreatePdf(new PdfPage(Native, "q 80 0 0 80 40 20 cm /Im0 Do Q"));
        var doc = (await ingestion.IngestAsync(new MemoryStream(bytes), "layer.pdf", "application/pdf", bytes.Length)).Document;
        var before = await store.ListChunksByDocumentAsync(doc.Id);
        var id = Assert.Single(before, c => !c.IsOcr).Id;
        Assert.Equal("information", Assert.Single(before, c => c.IsOcr).Content);
        var reOcr = await ingestion.ReOcrPageAsync(doc.Id, 1);
        Assert.Equal("information", Assert.Single(reOcr!.UpdatedChunks).Content);
        Assert.Equal(id, Assert.Single(await store.ListChunksByDocumentAsync(doc.Id), c => !c.IsOcr).Id);
    }

    private sealed class WrappedOcr : IOcrService
    {
        public Task<OcrResult> ExtractMarkdownAsync(byte[] imageBytes, string mimeType, string contextHint,
            CancellationToken ct = default) => Task.FromResult(new OcrResult("informa-\ntion", 0.9));
    }

    [Fact]
    public async Task LayoutKeepsASeparateFigureOverASearchableScan()
    {
        var ocr = new FixtureOcr();
        using var pdf = new MemoryStream(CreatePdf(new PdfPage(Native, Scan + "q 80 0 0 80 40 20 cm /Im0 Do Q")));
        var segments = await LayoutParser(ocr).ParseAsync(pdf, "overlay.pdf");
        Assert.Equal(Native, Assert.Single(segments, s => !s.IsOcr).Text);
        var image = Assert.Single(segments, s => s.IsOcr);
        Assert.Equal(1, ocr.CallCount);
        Assert.Equal(new double[] { 40, 20, 120, 100 }, image.SourceMeta!.Bbox);
    }

    [Fact]
    public async Task LayoutKeepsWrappedHeadingOnTheFollowingParagraph()
    {
        var title = "BT /F1 22 Tf 20 330 Td (Chapter Alpha) Tj ET\n"
            + "BT /F1 22 Tf 20 302 Td (Part One) Tj ET\n";
        using var pdf = new MemoryStream(CreatePdf(new PdfPage("", title + Line(20, 230, Native)
            + Line(20, 210, Hybrid))));
        var segments = await LayoutParser(new FixtureOcr()).ParseAsync(pdf, "title.pdf");
        var body = Assert.Single(segments, s => s.Text.Contains(Native));
        Assert.Equal("Chapter Alpha Part One", body.SectionTitle);
    }

    [Fact]
    public async Task LayoutRejectsEmptyScanOcrInsteadOfPublishingOnlyOtherPages()
    {
        using var pdf = new MemoryStream(CreatePdf(new(Native, ""), new(Hidden, Scan)));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LayoutParser(new EmptyOcr()).ParseAsync(pdf, "partial.pdf"));
    }

    private sealed class EmptyOcr : IOcrService
    {
        public Task<OcrResult> ExtractMarkdownAsync(byte[] imageBytes, string mimeType, string contextHint,
            CancellationToken ct = default) => Task.FromResult(new OcrResult(" ", 0.8));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public async Task LayoutCitesOriginalPdfCoordinatesAndIgnoresClippedText(int rotation)
    {
        var content = Line(140, 200, "Visible text") + Line(20, 20, "Outside")
            + "q 80 0 0 80 160 80 cm /Im0 Do Q";
        using var pdf = new MemoryStream(CreatePdf(new PdfPage("", content,
            $"/MediaBox [0 0 400 400] /CropBox [100 50 350 300] /Rotate {rotation}")));
        var segments = await LayoutParser(new FixtureOcr()).ParseAsync(pdf, "crop.pdf");
        var image = Assert.Single(segments, s => s.IsOcr);
        Assert.Equal(new double[] { 160, 80, 240, 160 }, image.SourceMeta!.Bbox);
        var text = Assert.Single(segments, s => !s.IsOcr);
        Assert.DoesNotContain("Outside", text.Text);
        Assert.InRange(text.SourceMeta!.Bbox![0], 139, 142);
        Assert.InRange(text.SourceMeta.Bbox[1], 196, 202);
    }

    [Fact]
    public async Task LayoutCarriesHeadingContextWithoutChangingTheEvidenceText()
    {
        using var pdf = new MemoryStream(CreatePdf(new PdfPage("", "BT /F1 22 Tf 20 330 Td (Chapter Alpha) Tj ET\n"
            + Line(20, 270, Native) + Line(20, 200, Hybrid))));
        var segments = await LayoutParser(new FixtureOcr()).ParseAsync(pdf, "heading.pdf");
        var body = Assert.Single(segments, s => s.Text == Native);
        Assert.Contains("Chapter Alpha", body.SectionTitle);
        Assert.Contains(body.TreePath!, b => b.Title == "Chapter Alpha");
    }

    [Fact]
    public async Task LayoutScopedChatCitesOnlyTheChosenColumn()
    {
        using var factory = new DocMindWebFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var ingestion = scope.ServiceProvider.GetRequiredService<DocumentIngestionService>();
        var commands = Scan + Line(20, 310, "Left article starts about clocks")
            + Line(215, 310, "Right article starts about Lisp")
            + Line(20, 195, "References for left article")
            + Line(215, 195, "Right article final paragraph");
        using var original = new MemoryStream(CreatePdf(new PdfPage("", commands)));
        var doc = (await ingestion.IngestAsync(original, "columns.pdf", "application/pdf", original.Length)).Document;
        var tree = await client.GetFromJsonAsync<JsonElement>($"/api/documents/{doc.Id}/tree");
        var column = Assert.Single(tree.GetProperty("nodes").EnumerateArray(),
            n => n.GetProperty("title").GetString() == "Column 1");
        using var chat = await client.PostAsJsonAsync("/api/chat/stream",
            new ChatRequest("What does the article say about clocks?", NotebookId: doc.NotebookId,
                SelectedNodeIds: [column.GetProperty("id").GetGuid()]));
        chat.EnsureSuccessStatusCode();
        var events = (await chat.Content.ReadAsStringAsync()).Split('\n')
            .Where(line => line.StartsWith("data: ", StringComparison.Ordinal))
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line[6..]));
        var citations = Assert.Single(events, e => e.GetProperty("type").GetString() == "citations")
            .GetProperty("citations").EnumerateArray().ToArray();
        Assert.NotEmpty(citations);
        Assert.All(citations, citation =>
        {
            var meta = citation.GetProperty("sourceMeta");
            Assert.Equal(1, meta.GetProperty("page").GetInt32());
            Assert.True(meta.GetProperty("bbox")[2].GetDouble() < 200);
            Assert.DoesNotContain("Lisp", citation.GetProperty("snippet").GetString());
        });
    }

    [Fact]
    public async Task LayoutKeepsFigureLabelsWithTheirSymbolsAndNeverInventsACrop()
    {
        using var pdf = new MemoryStream(CreatePdf(new PdfPage("", Scan + Line(20, 340, "Fig. 1.")
            + Line(30, 305, "P1") + Line(120, 305, "Q1") + Line(20, 180, Native))));
        var segments = await LayoutParser(new FixtureOcr()).ParseAsync(pdf, "diagram.pdf");
        var label = Assert.Single(segments, s => s.Text.Contains("Fig. 1."));
        Assert.Contains("P1", label.Text);
        Assert.Contains("Q1", label.Text);
        Assert.True(label.NeedsReview);
        Assert.Null(label.SourceMeta?.FigureUrl);
        Assert.Null(label.SourceMeta?.FigureIndex);
        Assert.DoesNotContain(Native, label.Text);
    }

    [Fact]
    public async Task LayoutReroutesLongButPunctuationHeavyScan()
    {
        using var pdf = new MemoryStream(CreatePdf(new PdfPage("", Scan +
            Line(20, 300, Native) + Line(20, 230, string.Concat(Enumerable.Repeat("! ", 30))))));
        var segment = Assert.Single(await LayoutParser(new FixtureOcr()).ParseAsync(pdf, "noisy.pdf"));
        Assert.True(segment.IsOcr);
    }

    [Theory]
    [InlineData("")]
    [InlineData(Scan)]
    public async Task LayoutKeepsIndependentColumnsInReadingOrder(string background)
    {
        var ocr = new FixtureOcr();
        var commands = background + Line(20, 310, "Left article starts about clocks")
            + Line(215, 310, "Right article starts about Lisp")
            + Line(20, 195, "References for left article")
            + Line(215, 195, "Right article final paragraph");
        using var pdf = new MemoryStream(CreatePdf(new PdfPage("", commands)));
        var segments = await LayoutParser(ocr).ParseAsync(pdf, "columns.pdf");
        var chunks = new MarkdownAwareTextChunker().Chunk(segments);
        Assert.Equal(0, ocr.CallCount);
        var text = string.Join('\n', chunks.Select(c => c.Content));
        Assert.Contains("References", text);
        Assert.Contains("Lisp", text);
        Assert.True(text.IndexOf("References", StringComparison.Ordinal) < text.IndexOf("Lisp", StringComparison.Ordinal));
        Assert.DoesNotContain(chunks, c => c.Content.Contains("left", StringComparison.OrdinalIgnoreCase) &&
            c.Content.Contains("right", StringComparison.OrdinalIgnoreCase));
        Assert.All(segments, s =>
        {
            Assert.Equal(1, s.SourceMeta?.Page);
            Assert.Equal(4, s.SourceMeta?.Bbox?.Count);
            Assert.NotNull(s.TreePath);
        });
    }

    [Fact]
    public async Task LayoutFiltersRecurringMarginsAndRepairsProseOnly()
    {
        var pages = Enumerable.Range(1, 5).Select(p => new PdfPage("", Line(30, 382, $"Journal issue {p}")
            + Line(30, 268, $"Example number {p} with informa-")
            + Line(30, 256, "tion about clocks and real-time.")
            + Line(30, 148, "Journal issue 99")
            + Line(30, 24, p <= 3 ? "Publication office" : "Distinct " + (p == 4 ? "ending" : "source"))
            + Line(30, 12, $"Page {p}"))).ToArray();
        using var pdf = new MemoryStream(CreatePdf(pages));
        var segments = await LayoutParser(new FixtureOcr()).ParseAsync(pdf, "journal.pdf");
        var text = string.Join('\n', segments.Select(s => s.Text));
        Assert.DoesNotContain("Journal issue 1", text);
        Assert.DoesNotContain("Publication office", text);
        Assert.DoesNotContain("Page 4", text);
        Assert.Contains("Distinct ending", text);
        Assert.Equal(5, segments.Count(s => s.Text.Contains("Journal issue 99")));
        Assert.Equal(5, segments.Count(s => s.Text.Contains("information about clocks and real-time.")));
    }

    [Fact]
    public async Task LayoutKeepsCleanScanTextButOcrsNoisyAndStalePages()
    {
        var ocr = new FixtureOcr();
        using var pdf = new MemoryStream(CreatePdf(
            new(Native, Scan), new(Hidden, Scan), new("", ""),
            new("x ! ! ! ! ! ! ! ! ! ! ! ! ! ! ! ! ! ! ! ! ! ! ! ! !", Scan),
            new(Hybrid, "q 80 0 0 80 40 20 cm /Im0 Do Q")));
        var segments = await LayoutParser(ocr).ParseAsync(pdf, "mixed.pdf");
        Assert.Equal(new int?[] { 1, 2, 4, 5, 5 }, segments.Select(s => s.PageNumber));
        Assert.Equal(new[] { false, true, true, false, true }, segments.Select(s => s.IsOcr));
        Assert.Equal(3, ocr.CallCount);
        Assert.Equal(Native, segments[0].Text);
        Assert.Null(segments[1].SourceMeta?.Bbox);
        Assert.Equal(1, segments[^1].SourceMeta?.FigureIndex);
    }

    [Fact]
    public async Task MissingConfiguredOcrFailsScansWithoutBlockingNativePages()
    {
        var parser = new PdfDocumentParser(new DocMind.Infrastructure.AI.MockOcrService(),
            ai: Options.Create(new AiOptions { Provider = "OpenAI" }));
        using var native = new MemoryStream(CreatePdf(new PdfPage(Native, "")));
        var text = Assert.Single(await parser.ParseAsync(native, "native.pdf"));
        Assert.False(text.IsOcr);

        using var scan = new MemoryStream(ScanPage());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => parser.ParseAsync(scan, "scan.pdf"));
        Assert.Contains("page 1 needs OCR", error.Message);
    }

    [Theory]
    [InlineData("/MediaBox [0 0 600 200] /Rotate 90", "q 600 0 0 200 0 0 cm /Im0 Do Q")]
    [InlineData("/MediaBox [0 0 600 400] /CropBox [150 100 450 300]", "q 300 0 0 200 150 100 cm /Im0 Do Q")]
    public async Task AdaptiveRecognizesFullScansOnRotatedAndCroppedPages(string boxes, string image)
    {
        var ocr = new FixtureOcr();
        var parser = new PdfDocumentParser(ocr, options: Options.Create(new IngestionOptions
        {

        }));
        using var pdf = new MemoryStream(CreatePdf(new PdfPage(Native, image, boxes)));
        var segment = Assert.Single(await parser.ParseAsync(pdf, "scan.pdf"));

        Assert.True(segment.IsOcr);
        Assert.Equal(1, segment.PageNumber);
        Assert.Null(segment.SourceMeta?.Bbox);
    }

    [ConverterFact]
    public async Task FullPageVisionRendersTheVisibleCropBox()
    {
        var ocr = new FixtureOcr();
        var parser = new PdfDocumentParser(ocr, fullPageVision: new FullPageVisionPdfExtractor());
        using var pdf = new MemoryStream(CreatePdf(new PdfPage(Hidden,
            "q 600 0 0 300 0 0 cm /Im0 Do Q",
            "/MediaBox [0 0 600 300] /CropBox [100 50 400 250]")));
        Assert.Single(await parser.ParseAsync(pdf, "cropped.pdf"));

        Assert.Equal(1.5, ocr.ImageAspectRatio!.Value, precision: 2);
    }

    [Fact]
    public async Task EmbeddedImageFallbackCannotExposePixelsOutsideTheVisiblePage()
    {
        var ocr = new FixtureOcr();
        var parser = new PdfDocumentParser(ocr, options: Options.Create(new IngestionOptions
        {

        }));
        using var pdf = new MemoryStream(CreatePdf(new PdfPage(Native,
            "q 400 0 0 400 0 0 cm /Im0 Do Q", "/MediaBox [0 0 400 400] /CropBox [100 100 300 300]")));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await parser.ParseAsync(pdf, "off-page.pdf"));
        Assert.Equal(0, ocr.CallCount);
    }

    [Fact]
    public async Task MixedPagesKeepTheirOrderAndUseAFullImageWithoutPoppler()
    {
        var ocr = new FixtureOcr();
        var parser = new PdfDocumentParser(ocr, options: Options.Create(new IngestionOptions
        {

            MaxOcrParallelism = 2
        }));
        using var pdf = new MemoryStream(CreatePdf(
            new(Hybrid, "q 80 0 0 80 40 20 cm /Im0 Do Q"),
            new(Hidden, "q 400 0 0 400 0 0 cm /Im0 Do Q"),
            new(Native, "")));
        using var scope = OcrIngestionScope.Begin(Guid.NewGuid(), ocr.Tenant, ocr.Account, ocr.Attempt);

        var segments = await parser.ParseAsync(pdf, "mixed.pdf");
        Assert.Equal(new int?[] { 1, 1, 2, 3 }, segments.Select(segment => segment.PageNumber));
        Assert.Equal(new[] { false, true, true, false }, segments.Select(segment => segment.IsOcr));
        Assert.Equal(1, segments[1].SourceMeta?.FigureIndex);
        Assert.NotNull(segments[1].SourceMeta?.Bbox);
        Assert.Null(segments[2].SourceMeta?.Bbox);
        Assert.DoesNotContain(segments, segment => segment.Text.Contains(Hidden, StringComparison.Ordinal));
        Assert.Equal(2, ocr.CallCount);
    }

    [Fact]
    public async Task OcrWindowsLimitConcurrentCallsAndPreserveScopeAcrossPages()
    {
        var ocr = new FixtureOcr(waitForCalls: 2, pause: true);
        var parser = new PdfDocumentParser(ocr, options: Options.Create(new IngestionOptions
        {

            MaxOcrParallelism = 2
        }));
        var hybrid = new PdfPage(Hybrid, "q 80 0 0 80 40 20 cm /Im0 Do Q");
        var scan = new PdfPage(Hidden, "q 400 0 0 400 0 0 cm /Im0 Do Q");
        using var pdf = new MemoryStream(CreatePdf(hybrid, scan, hybrid, scan));
        using var scope = OcrIngestionScope.Begin(Guid.NewGuid(), ocr.Tenant, ocr.Account, ocr.Attempt);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = parser.ParseAsync(pdf, "windows.pdf", deadline.Token);
        await ocr.Entered.WaitAsync(deadline.Token);
        Assert.Equal(2, ocr.CallCount);
        ocr.Release();

        var segments = await pending;
        Assert.Equal(new int?[] { 1, 1, 2, 3, 3, 4 }, segments.Select(segment => segment.PageNumber));
        Assert.Equal(4, ocr.CallCount);
    }

    [Theory]
    [InlineData("q 200 0 0 200 0 0 cm /Im0 Do Q")]
    [InlineData("q 400 0 0 200 0 0 cm /Im0 Do Q q 400 0 0 200 0 200 cm /Im0 Do Q")]
    public async Task APartialOrTiledScanCannotSubstituteForAFullPage(string images)
    {
        var ocr = new FixtureOcr();
        var parser = new PdfDocumentParser(ocr, options: Options.Create(new IngestionOptions()));
        using var pdf = new MemoryStream(CreatePdf(new PdfPage(Hidden, images)));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await parser.ParseAsync(pdf, "incomplete-scan.pdf"));
        Assert.Contains("page 1", error.Message);
        Assert.Equal(0, ocr.CallCount);
    }

    [Fact]
    public async Task AdaptivePropagatesCallerCancellation()
    {
        var ocr = new FixtureOcr(waitForCalls: 1, pause: true);
        var parser = new PdfDocumentParser(ocr, options: Options.Create(new IngestionOptions()));
        using var pdf = new MemoryStream(CreatePdf(new PdfPage(Hidden, "q 400 0 0 400 0 0 cm /Im0 Do Q")));
        using var scope = OcrIngestionScope.Begin(Guid.NewGuid(), ocr.Tenant, ocr.Account, ocr.Attempt);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = parser.ParseAsync(pdf, "cancelled.pdf", cancellation.Token);
        await ocr.Entered.WaitAsync(cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
        Assert.Equal(1, ocr.CallCount);
    }

    [Fact]
    public void RegisteredChunkerRepeatsHeadersOfSplitTables()
    {
        using var factory = new DocMindWebFactory();
        var chunker = factory.Services.GetRequiredService<ITextChunker>();
        const string header = "| Name | Value |\n| --- | --- |";
        var text = header + "\n" + string.Join('\n', Enumerable.Range(1, 8).Select(i => $"| Row {i} | Metric {i} |"));
        var chunks = chunker.Chunk([new ParsedSegment(text, 2, "Table")], maxChars: 85, overlapChars: 12);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, chunk => Assert.StartsWith(header, chunk.Content));
    }

    [ConverterFact]
    public async Task UploadedMixedPdfUsesPopplerAndPreservesTheScanCitationPage()
    {
        var ocr = new FixtureOcr();
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(builder => builder
            .ConfigureTestServices(services => services.AddSingleton<IOcrService>(ocr)));
        using var client = factory.CreateClient();
        using var form = new MultipartFormDataContent();
        using var bytes = new ByteArrayContent(CreatePdf(new(Native, ""),
            new(Hybrid, "q 80 0 0 80 40 20 cm /Im0 Do Q"),
            new(Hidden, "q 400 0 0 200 0 0 cm /Im0 Do Q q 400 0 0 200 0 200 cm /Im0 Do Q")));
        bytes.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(bytes, "file", "adaptive-mixed.pdf");
        using var upload = await client.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var initial = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var jobId = initial.GetProperty("jobId").GetGuid();
        var docId = initial.GetProperty("id").GetGuid();
        var notebookId = initial.GetProperty("notebookId").GetGuid();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        while (true)
        {
            var job = await client.GetFromJsonAsync<JsonElement>($"/api/jobs/{jobId}", deadline.Token);
            var status = job.GetProperty("status").GetString();
            if (status == "Ready")
            {
                Assert.Equal(3, job.GetProperty("processedPages").GetInt32());
                Assert.Equal(3, job.GetProperty("totalPages").GetInt32());
                foreach (var route in new[] { "native", "hybrid", "vision" })
                    Assert.Equal(1, job.GetProperty("routes").GetProperty(route).GetInt32());
                break;
            }
            Assert.NotEqual("Failed", status);
            await Task.Delay(100, deadline.Token);
        }

        var stored = await client.GetFromJsonAsync<JsonElement>($"/api/documents/{docId}/chunks");
        var chunks = stored.EnumerateArray().ToArray();
        Assert.Equal(new[] { 1, 2, 2, 3 }, chunks.Select(chunk => chunk.GetProperty("pageNumber").GetInt32()));
        Assert.DoesNotContain(chunks, chunk => chunk.GetProperty("content").GetString()!.Contains(Hidden, StringComparison.Ordinal));
        Assert.Equal(2, ocr.CallCount);
        var chat = await client.PostAsJsonAsync("/api/chat/stream", new ChatRequest("What is recorded on the scanned page?",
            NotebookId: notebookId, DocumentIdFilter: docId, TopK: 4));
        chat.EnsureSuccessStatusCode();
        var stream = await chat.Content.ReadAsStringAsync();
        Assert.Contains("\"type\":\"done\"", stream);
        var events = stream.Split('\n')
            .Where(line => line.StartsWith("data: ", StringComparison.Ordinal))
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line[6..]));
        var citations = Assert.Single(events, item => item.GetProperty("type").GetString() == "citations")
            .GetProperty("citations").EnumerateArray();
        Assert.Contains(citations, item => item.GetProperty("isOcr").GetBoolean()
            && item.GetProperty("sourceMeta").GetProperty("page").GetInt32() == 3);
    }

    private sealed class FixtureOcr(int waitForCalls = 0, bool pause = false) : IOcrService
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _callCount;
        public int CallCount => _callCount;
        public Task Entered => _entered.Task;
        public void Release() => _released.TrySetResult();
        public Guid Tenant { get; } = Guid.NewGuid();
        public Guid Account { get; } = Guid.NewGuid();
        public Guid Attempt { get; } = Guid.NewGuid();
        public double? ImageAspectRatio { get; private set; }

        public async Task<OcrResult> ExtractMarkdownAsync(byte[] imageBytes, string mimeType, string contextHint,
            CancellationToken ct = default)
        {
            if (mimeType == "image/png" && contextHint.StartsWith("cropped.pdf", StringComparison.Ordinal))
                ImageAspectRatio = (double)BinaryPrimitives.ReadInt32BigEndian(imageBytes.AsSpan(16, 4)) /
                    BinaryPrimitives.ReadInt32BigEndian(imageBytes.AsSpan(20, 4));
            if (waitForCalls > 0)
            {
                Assert.Equal(Tenant, OcrIngestionScope.CurrentTenantId);
                Assert.Equal(Account, OcrIngestionScope.CurrentAccountId);
                Assert.Equal(Attempt, OcrIngestionScope.CurrentAssetAttemptId);
            }
            OcrIngestionScope.CheckFileAllowance(4);
            if (Interlocked.Increment(ref _callCount) >= waitForCalls) _entered.TrySetResult();
            if (pause) await _released.Task.WaitAsync(ct);
            return new($"Scripted OCR evidence from {contextHint}.", 0.9);
        }
    }

    private sealed record PdfPage(string Text, string Images, string Boxes = "/MediaBox [0 0 400 400]");

    internal static byte[] ScanPage()
        => CreatePdf(new PdfPage(Hidden, "q 400 0 0 400 0 0 cm /Im0 Do Q"));

    internal static byte[] TwoHybridPages()
    {
        var page = new PdfPage(Hybrid, "q 80 0 0 80 40 20 cm /Im0 Do Q");
        return CreatePdf(page, page);
    }

    private static byte[] CreatePdf(params PdfPage[] pages)
    {
        var rgb = new byte[80 * 80 * 3];
        new Random(47).NextBytes(rgb);
        using var pdf = new MemoryStream();
        var offsets = new List<long>();
        void Write(string text) => pdf.Write(Encoding.ASCII.GetBytes(text));
        void Object(string text, byte[]? binary = null)
        {
            offsets.Add(pdf.Position);
            Write($"{offsets.Count} 0 obj\n{text}");
            if (binary is not null)
            {
                pdf.Write(binary);
                Write("\nendstream");
            }
            Write("\nendobj\n");
        }

        Write("%PDF-1.4\n");
        Object("<< /Type /Catalog /Pages 2 0 R >>");
        var children = string.Join(' ', Enumerable.Range(0, pages.Length).Select(i => $"{5 + i * 2} 0 R"));
        Object($"<< /Type /Pages /Kids [{children}] /Count {pages.Length} >>");
        Object("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        Object($"<< /Type /XObject /Subtype /Image /Width 80 /Height 80 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Length {rgb.Length} >>\nstream\n", rgb);
        for (var i = 0; i < pages.Length; i++)
        {
            var page = pages[i];
            var content = $"{page.Images}\nBT /F1 10 Tf 20 350 Td ({page.Text}) Tj ET\n";
            Object($"<< /Type /Page /Parent 2 0 R {page.Boxes} /Contents {6 + i * 2} 0 R /Resources << /Font << /F1 3 0 R >> /XObject << /Im0 4 0 R >> >> >>");
            Object($"<< /Length {content.Length} >>\nstream\n{content}endstream");
        }

        var crossReference = pdf.Position;
        Write($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{crossReference}\n%%EOF\n");
        return pdf.ToArray();
    }
}
