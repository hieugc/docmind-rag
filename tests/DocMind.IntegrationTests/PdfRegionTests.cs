using System.Net;
using System.Net.Http.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Parsing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace DocMind.IntegrationTests;

public sealed class PdfRegionTests
{
    [ConverterFact]
    public async Task RegionsPersistTableCellsAndReviewableCropsWithPageProvenance()
    {
        var sidecar = new LayoutHandler();
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(b => b.UseSetting("Ingestion:PdfLayoutRegions", "true")
            .UseSetting("Ingestion:PdfLayoutSidecarUrl", "http://docling.test/v1/convert/file")
            .ConfigureTestServices(services => services.AddHttpClient(nameof(LayoutSidecarPdfExtractor))
                .ConfigurePrimaryHttpMessageHandler(() => sidecar)));
        using var scope = factory.Services.CreateScope();
        var ingestion = scope.ServiceProvider.GetRequiredService<DocumentIngestionService>();
        var source = AdaptivePdfTests.ScanPage();
        var doc = (await ingestion.IngestAsync(new MemoryStream(source), "regions.pdf", "application/pdf", source.Length)).Document;
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var chunks = await store.ListChunksByDocumentAsync(doc.Id);
        var table = Assert.Single(chunks, c => c.Content.Contains("Sales"));
        Assert.Contains("42", table.Content);
        Assert.Equal(1, table.PageNumber);
        var sheet = await scope.ServiceProvider.GetRequiredService<IStructuredTableStore>()
            .ReadSheetPreviewAsync(doc.Id, null, 1, 20);
        Assert.NotNull(sheet);
        Assert.True(sidecar.ReceivedPng);
        var images = await scope.ServiceProvider.GetRequiredService<IOcrPageStorage>().GetPageImagesAsync(doc.Id, 1);
        Assert.Equal(2, images.Count);
        Assert.All(images, i =>
        {
            Assert.NotNull(i.SourceMeta?.FigureUrl);
            Assert.InRange(System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(i.Bytes.AsSpan(16)), 1, 600);
        });
        Assert.Contains(images, i => i.SourceMeta!.Bbox!.SequenceEqual(new double[] { 10, 100, 100, 180 }));
        Assert.Equal(2, chunks.Count(c => c.IsOcr));
        Assert.DoesNotContain(chunks, c => c.Content.Contains("unverified equation"));
        Assert.Equal(2, (await ingestion.ReOcrPageAsync(doc.Id, 1))!.UpdatedChunks.Count);
    }

    [ConverterFact]
    public async Task MalformedRegionsFailInsteadOfIndexingAnAlternateResult()
    {
        var handler = new InvalidRegions();
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(b => b.UseSetting("Ingestion:PdfLayoutRegions", "true")
            .UseSetting("Ingestion:PdfLayoutSidecarUrl", "http://docling.test/v1/convert/file")
            .ConfigureTestServices(services => services.AddHttpClient(nameof(LayoutSidecarPdfExtractor))
                .ConfigurePrimaryHttpMessageHandler(() => handler)));
        var parser = factory.Services.GetServices<IDocumentParser>().OfType<PdfDocumentParser>().Single();
        using var source = new MemoryStream(AdaptivePdfTests.ScanPage());
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => parser.ParseAsync(source, "fixture.pdf"));
        Assert.Contains("page 1", error.Message);
        Assert.Equal(1, handler.Calls);
    }

    private sealed class InvalidRegions : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"status":"success","document":{"json_content":{"pages":{"1":{"size":{"width":400,"height":400}}},
                    "pictures":[{"prov":[{"page_no":1,"bbox":{"l":-1,"t":80,"r":10,"b":10}}]}]}}}
                    """)
            });
        }
    }

    private sealed class LayoutHandler : HttpMessageHandler
    {
        public bool ReceivedPng { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ReceivedPng = ((MultipartFormDataContent)request.Content!).First().Headers.ContentType?.MediaType == "image/png";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"status":"success","document":{"json_content":{
                    "pages":{"1":{"size":{"width":420,"height":200}}},
                    "texts":[{"label":"formula","text":"unverified equation","prov":[{"page_no":1,"bbox":{"l":170,"b":40,"r":250,"t":80}}]}],
                    "pictures":[{"prov":[{"page_no":1,"bbox":{"coord_origin":"TOPLEFT","l":10,"t":20,"r":100,"b":100}}]}],
                    "tables":[{"prov":[{"page_no":1,"bbox":{"l":100,"b":20,"r":160,"t":100}}],
                    "data":{"num_rows":2,"num_cols":1,"table_cells":[
                    {"text":"Sales","column_header":true,"start_row_offset_idx":0,"start_col_offset_idx":0},
                    {"text":"42","start_row_offset_idx":1,"start_col_offset_idx":0}]}}]}}}
                    """)
            });
        }
    }
}
