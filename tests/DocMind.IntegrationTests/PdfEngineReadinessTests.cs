using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace DocMind.IntegrationTests;

public sealed class PdfEngineReadinessTests
{
    [Fact]
    public async Task MissingEngineRejectsReadinessAndPdfBeforeQueueing()
    {
        using var db = TestPostgresDatabase.Create();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .UseEnvironment("Development")
            .UseSetting("Persistence:AutoMigrateOnStartup", "false")
            .UseSetting("ConnectionStrings:DefaultConnection", db.ConnectionString)
            .UseSetting("Ai:Provider", "Mock")
            .UseSetting("Ingestion:LayoutModelPath", "/nonexistent/doclayout_yolo.onnx"));
        using var client = factory.CreateClient();
        using var ready = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        var failure = await ready.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("OCR_ENGINE_UNAVAILABLE", failure.GetProperty("code").GetString());
        using var form = new MultipartFormDataContent();
        using var bytes = new ByteArrayContent(IngestionSecurityTests.CreateHybridPdf());
        bytes.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(bytes, "file", "scan.pdf");
        using var upload = await client.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, upload.StatusCode);
        Assert.Equal("OCR_ENGINE_UNAVAILABLE", (await upload.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }
}
