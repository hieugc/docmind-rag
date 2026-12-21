using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Parsing;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Ocr;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocMind.IntegrationTests;

public sealed class IngestionSecurityTests : IClassFixture<DocMindWebFactory>
{
    private readonly HttpClient _client;
    private const string NativeText = "Hybrid document line with over forty native PDF characters.";

    public IngestionSecurityTests(DocMindWebFactory factory) => _client = factory.CreateClient();

    [Fact]
    public async Task HybridPdfIndexesNativeTextAndFigureAndReOcrPreservesNativeChunk()
    {
        var (docId, job) = await UploadAsync("hybrid.pdf", CreateHybridPdf(), "application/pdf");
        Assert.Equal("Ready", job.GetProperty("status").GetString());
        var chunks = await _client.GetFromJsonAsync<JsonElement>($"/api/documents/{docId}/chunks");
        var native = Assert.Single(chunks.EnumerateArray(), c => !c.GetProperty("isOcr").GetBoolean());
        Assert.Contains("forty native PDF characters", native.GetProperty("content").GetString());
        var figure = Assert.Single(chunks.EnumerateArray(), c => c.GetProperty("isOcr").GetBoolean());
        Assert.Equal(1, figure.GetProperty("sourceMeta").GetProperty("figureIndex").GetInt32());
        Assert.Equal(1, figure.GetProperty("sourceMeta").GetProperty("page").GetInt32());

        using var refresh = await _client.PostAsync($"/api/documents/{docId}/pages/1/re-ocr", null);
        refresh.EnsureSuccessStatusCode();
        var after = await _client.GetFromJsonAsync<JsonElement>($"/api/documents/{docId}/chunks");
        Assert.Contains(after.EnumerateArray(), c => c.GetProperty("id").GetGuid() == native.GetProperty("id").GetGuid());
        Assert.DoesNotContain(after.EnumerateArray(), c => c.GetProperty("id").GetGuid() == figure.GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task XmlUploadPreservesAttributesLeafTextAndXPath()
    {
        var xml = """
            <Invoice><Items><Item>One</Item><Item>Two</Item><Item sku="Q3">Three</Item></Items></Invoice>
            """;
        var (docId, job) = await UploadAsync("invoice.xml", Encoding.UTF8.GetBytes(xml), "text/xml");
        Assert.Equal("Ready", job.GetProperty("status").GetString());
        var chunks = await _client.GetFromJsonAsync<JsonElement>($"/api/documents/{docId}/chunks");
        var last = Assert.Single(chunks.EnumerateArray(), c => c.GetProperty("content").GetString()!.Contains("Three"));
        Assert.Contains("@sku: Q3", last.GetProperty("content").GetString());
        Assert.Equal("/Invoice/Items/Item[3]", last.GetProperty("sourceMeta").GetProperty("xpath").GetString());
    }

    [Fact]
    public async Task XmlUploadRejectsDtdBeforeIndexing()
    {
        const string xml = "<!DOCTYPE Invoice><Invoice>Data</Invoice>";
        var (docId, job) = await UploadAsync("declared.xml", Encoding.UTF8.GetBytes(xml), "application/xml");
        Assert.Equal("Failed", job.GetProperty("status").GetString());
        Assert.Contains("DTD", job.GetProperty("errorMessage").GetString());
        var chunks = await _client.GetFromJsonAsync<JsonElement>($"/api/documents/{docId}/chunks");
        Assert.Empty(chunks.EnumerateArray());
    }

    [Theory]
    [InlineData(1, 2048, 200, "entry limit")]
    [InlineData(5, 100, 200, "expansion limit")]
    [InlineData(5, 2048, 1, "expansion limit")]
    public async Task OfficeParsersRejectArchivesOutsideConfiguredBudget(
        int entries, int bytes, int ratio, string expectedError)
    {
        using var input = new MemoryStream();
        using (var zip = new ZipArchive(input, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in new[] { "part1.txt", "part2.txt" })
            {
                using var entry = zip.CreateEntry(name).Open();
                await entry.WriteAsync(Encoding.UTF8.GetBytes(new string('A', 128)));
            }
        }

        var limits = Options.Create(new IngestionOptions
        {
            MaxArchiveEntries = entries,
            MaxDecompressedBytes = bytes,
            MaxArchiveCompressionRatio = ratio
        });
        input.Position = 0;
        var docError = await Assert.ThrowsAsync<InvalidDataException>(
            () => new DocxDocumentParser(limits).ParseAsync(input, "budget.docx"));
        Assert.Contains(expectedError, docError.Message);
        input.Position = 0;
        var xlsxError = await Assert.ThrowsAsync<InvalidDataException>(
            () => new SpreadsheetDocumentParser(limits).ParseAsync(input, "budget.xlsx"));
        Assert.Contains(expectedError, xlsxError.Message);
    }

    [Fact]
    public async Task FileOcrLimitRejectsAdditionalImagePagesBeforeIndexing()
    {
        using var factory = new DocMindWebFactory().WithWebHostBuilder(builder =>
            builder.UseSetting("Ingestion:MaxOcrPagesPerFile", "0"));
        using var client = factory.CreateClient();
        var (_, job) = await UploadAsync("ocr-disabled.pdf", CreateHybridPdf(), "application/pdf", client);
        Assert.Equal("Failed", job.GetProperty("status").GetString());
        Assert.Contains("OCR file limit", job.GetProperty("errorMessage").GetString());
    }

    [Fact]
    public async Task EnforcedAuthAllowsBothProbesWithoutCredentials()
    {
        using var factory = new EnforcedAuthWebFactory();
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/documents")).StatusCode);
    }

    [Fact]
    public async Task LayoutModeUsesSidecarConversionAndKeepsBoundingBox()
    {
        using var http = new HttpClient(new SidecarHandler());
        var options = Options.Create(new IngestionOptions
        {
            PdfLayoutMode = PdfLayoutMode.LayoutSidecar,
            PdfLayoutSidecarUrl = new Uri("http://docling.test/v1/convert/file")
        });
        var adapter = new LayoutSidecarPdfExtractor(new FixedClientFactory(http), options);
        var parser = new PdfDocumentParser(new MockOcrService(), options: options, layoutSidecar: adapter);
        using var input = new MemoryStream(CreateHybridPdf());
        var segment = Assert.Single(await parser.ParseAsync(input, "layout.pdf"));
        Assert.Equal("Sidecar text", segment.Text);
        Assert.Equal(2, segment.PageNumber);
        Assert.Equal([10, 20, 60, 90], segment.SourceMeta?.Bbox);
    }

    [ConverterFact]
    public async Task LegacyDocAndFullPageVisionUseRealConverters()
    {
        await using var document = File.OpenRead(Environment.GetEnvironmentVariable("DOCMIND_TEST_LEGACY_DOC")!);
        var legacy = new LegacyDocParser(new DocxDocumentParser(), NullLogger<LegacyDocParser>.Instance);
        var docChunks = await legacy.ParseAsync(document, "sample.doc");
        Assert.Contains(docChunks, segment => segment.Text.Contains("DocMind DOC fixture"));

        var options = Options.Create(new IngestionOptions { PdfLayoutMode = PdfLayoutMode.FullPageVision });
        var storage = new FileSystemOcrPageStorage(Options.Create(new OcrStorageOptions()));
        var vision = new FullPageVisionPdfExtractor(new MockOcrService(), storage);
        var parser = new PdfDocumentParser(new MockOcrService(), options: options, fullPageVision: vision);
        using var pdf = new MemoryStream(CreateHybridPdf());
        var segment = Assert.Single(await parser.ParseAsync(pdf, "full-page.pdf"));
        Assert.True(segment.IsOcr);
        Assert.Equal(1, segment.PageNumber);
    }

    [Fact]
    public async Task PostgreSqlOfflineLeavesLivenessAvailableAndReadinessUnavailable()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .UseSetting("Persistence:UseInMemoryStore", "false")
            .UseSetting("Persistence:AutoMigrateOnStartup", "false")
            .UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=1;Database=postgres;Username=docmind;Timeout=1"));
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        using var readiness = await client.GetAsync("/health/ready");
        Assert.True(readiness.StatusCode == HttpStatusCode.ServiceUnavailable, await readiness.Content.ReadAsStringAsync());
    }

    private async Task<(Guid DocumentId, JsonElement Job)> UploadAsync(
        string fileName, byte[] content, string mime, HttpClient? client = null)
    {
        client ??= _client;
        using var form = new MultipartFormDataContent();
        using var bytes = new ByteArrayContent(content);
        bytes.Headers.ContentType = new MediaTypeHeaderValue(mime);
        form.Add(bytes, "file", fileName);
        using var response = await client.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var document = await response.Content.ReadFromJsonAsync<JsonElement>();
        var jobId = document.GetProperty("jobId").GetGuid();
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var job = await client.GetFromJsonAsync<JsonElement>($"/api/jobs/{jobId}");
            if (job.GetProperty("status").GetString() is "Ready" or "Failed")
                return (document.GetProperty("id").GetGuid(), job);
            await Task.Delay(30);
        }
        throw new TimeoutException($"Job {jobId} did not finish.");
    }

    internal static byte[] CreateHybridPdf()
    {
        var rgb = new byte[80 * 80 * 3];
        new Random(42).NextBytes(rgb);
        const string stream = "q 80 0 0 80 40 20 cm /Im0 Do Q\n";
        var content = $"BT /F1 10 Tf 20 150 Td ({NativeText}) Tj ET\n" + stream;
        using var pdf = new MemoryStream();
        var offsets = new List<long>();
        void Write(string value) => pdf.Write(Encoding.ASCII.GetBytes(value));
        void Object(string value, byte[]? binary = null)
        {
            offsets.Add(pdf.Position);
            Write($"{offsets.Count} 0 obj\n{value}");
            if (binary is not null)
            {
                pdf.Write(binary);
                Write("\nendstream");
            }
            Write("\nendobj\n");
        }

        Write("%PDF-1.4\n");
        Object("<< /Type /Catalog /Pages 2 0 R >>");
        Object("<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        Object("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 420 200] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> /XObject << /Im0 6 0 R >> >> >>");
        Object($"<< /Length {content.Length} >>\nstream\n{content}endstream");
        Object("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        Object($"<< /Type /XObject /Subtype /Image /Width 80 /Height 80 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Length {rgb.Length} >>\nstream\n", rgb);
        var crossReference = pdf.Position;
        Write($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{crossReference}\n%%EOF\n");
        return pdf.ToArray();
    }

    private sealed class FixedClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class SidecarHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.IsType<MultipartFormDataContent>(request.Content);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"status":"success","document":{"json_content":{"texts":[{"text":"Sidecar text",
                    "prov":[{"page_no":2,"bbox":{"l":10,"b":20,"r":60,"t":90}}]}]}}}
                    """)
            });
        }
    }
}

public sealed class ConverterFactAttribute : FactAttribute
{
    public ConverterFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOCMIND_TEST_LEGACY_DOC")))
            Skip = "Set DOCMIND_TEST_LEGACY_DOC and make soffice and pdftoppm available on PATH.";
    }
}
