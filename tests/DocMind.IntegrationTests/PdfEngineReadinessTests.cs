using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Amazon.S3;
using DocMind.Application.Abstractions;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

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

    [PostgresFact]
    public async Task UnwritableObjectStorageFailsReadinessWhileKeepingLiveHealthy()
    {
        var blockingFile = Path.Combine(Path.GetTempPath(), $"docmind-storage-blocker-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(blockingFile, "not-a-directory");
        try
        {
            using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                TestPostgresDatabase.ConfigureWebHost(builder, enforcedAuth: false);
                builder.UseSetting("Storage:Provider", "Local");
                builder.UseSetting("Storage:LocalRoot", blockingFile);
            });
            using var client = factory.CreateClient();

            using var live = await client.GetAsync("/health/live");
            Assert.Equal(HttpStatusCode.OK, live.StatusCode);

            using var ready = await client.GetAsync("/health/ready");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
            var body = await ready.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("STORAGE_UNAVAILABLE", body.GetProperty("code").GetString());
        }
        finally
        {
            File.Delete(blockingFile);
        }
    }

    [PostgresFact]
    public async Task FailingS3BucketProbeFailsReadinessWhileKeepingLiveHealthy()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            TestPostgresDatabase.ConfigureWebHost(builder, enforcedAuth: false);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IObjectStorage>();
                services.RemoveAll<IObjectStorageReadiness>();
                var s3Proxy = DispatchProxy.Create<IAmazonS3, FailingS3Proxy>();
                var s3Store = new S3ObjectStorage(s3Proxy, Options.Create(new ObjectStorageOptions
                {
                    Provider = "S3",
                    Bucket = "missing-readiness-bucket"
                }));
                services.AddSingleton<IObjectStorage>(s3Store);
                services.AddSingleton<IObjectStorageReadiness>(s3Store);
            });
        });
        using var client = factory.CreateClient();

        using var live = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);

        using var ready = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        var body = await ready.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("STORAGE_UNAVAILABLE", body.GetProperty("code").GetString());
    }

    public class FailingS3Proxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => throw new AmazonS3Exception("Bucket unavailable", Amazon.Runtime.ErrorType.Receiver, "NoSuchBucket", "req-1", HttpStatusCode.NotFound);
    }
}
