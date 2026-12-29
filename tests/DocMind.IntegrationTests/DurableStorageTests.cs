using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace DocMind.IntegrationTests;

public sealed class DurableStorageTests
{
    [Fact]
    public async Task LocalStreamsOriginalAndPublishedFiguresWithTenantIsolation()
    {
        var folder = Directory.CreateTempSubdirectory("docmind-storage-test-");
        try
        {
            using var factory = Factory(builder => builder.UseSetting("Storage:LocalRoot", folder.FullName));
            await VerifyContentRoutesAsync(factory);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [MinioFact]
    public async Task MinioStreamsOriginalAndPublishedFiguresWithTenantIsolation()
    {
        var endpoint = Environment.GetEnvironmentVariable("DOCMIND_TEST_MINIO")!;
        var bucket = $"docmind-test-{Guid.NewGuid():N}";
        using var s3 = new AmazonS3Client(new AmazonS3Config
        {
            ServiceURL = endpoint, AuthenticationRegion = "us-east-1", ForcePathStyle = true
        });
        await s3.PutBucketAsync(new PutBucketRequest { BucketName = bucket, UseClientRegion = true });
        try
        {
            using var factory = Factory(builder => builder
                .UseSetting("Storage:Provider", "S3").UseSetting("Storage:Bucket", bucket)
                .UseSetting("Storage:ServiceUrl", endpoint).UseSetting("Storage:ForcePathStyle", "true"));
            await VerifyContentRoutesAsync(factory);
        }
        finally
        {
            var list = await s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket });
            if (list.S3Objects is { Count: > 0 })
            {
                await s3.DeleteObjectsAsync(new DeleteObjectsRequest
                {
                    BucketName = bucket, Objects = list.S3Objects.Select(item => new KeyVersion { Key = item.Key }).ToList()
                });
            }
            await s3.DeleteBucketAsync(bucket);
        }
    }

    [Fact]
    public async Task ReplacementBecomesTheOnlySearchableVersionAndFailedUpdateLeavesItActive()
    {
        var folder = Directory.CreateTempSubdirectory("docmind-versions-test-");
        try
        {
            using var factory = Factory(builder => builder.UseSetting("Storage:LocalRoot", folder.FullName));
            using var api = TenantClient(factory);
            var first = await UploadAsync(api, "Policy.md", Encoding.UTF8.GetBytes("The annual amount is forty points."), "text/markdown");
            await WaitForJobAsync(api, first.JobId, "Ready");
            var second = await UploadAsync(api, "policy.md", Encoding.UTF8.GetBytes("The annual amount is ninety points."), "text/markdown");
            await WaitForJobAsync(api, second.JobId, "Ready");
            var versions = await api.GetFromJsonAsync<JsonElement>("/api/documents");
            var archived = Assert.Single(versions.EnumerateArray(), doc => doc.GetProperty("id").GetGuid() == first.Id);
            var active = Assert.Single(versions.EnumerateArray(), doc => doc.GetProperty("id").GetGuid() == second.Id);
            Assert.False(archived.GetProperty("isActive").GetBoolean());
            Assert.True(active.GetProperty("isActive").GetBoolean());
            Assert.Equal(2, active.GetProperty("version").GetInt32());
            Assert.Equal(first.Id, active.GetProperty("replacesDocumentId").GetGuid());

            using var html = await api.GetAsync($"/api/documents/{first.Id}/content");
            Assert.Contains("forty", await html.Content.ReadAsStringAsync());
            using var chat = await api.PostAsJsonAsync("/api/chat/stream", new { query = "annual amount", notebookId = first.NotebookId });
            var answer = await chat.Content.ReadAsStringAsync();
            Assert.Contains("ninety", answer);
            Assert.DoesNotContain("forty", answer);
            using var stale = await api.PostAsJsonAsync("/api/chat/stream",
                new { query = "annual amount", documentIds = new[] { first.Id }, notebookId = first.NotebookId });
            var staleAnswer = await stale.Content.ReadAsStringAsync();
            Assert.DoesNotContain("ninety", staleAnswer);
            Assert.DoesNotContain("forty", staleAnswer);

            var failed = await UploadAsync(api, "policy.md", Encoding.UTF8.GetBytes("   "), "text/markdown");
            await WaitForJobAsync(api, failed.JobId, "Failed");
            var after = await api.GetFromJsonAsync<JsonElement>("/api/documents");
            Assert.True(Assert.Single(after.EnumerateArray(), doc => doc.GetProperty("id").GetGuid() == second.Id)
                .GetProperty("isActive").GetBoolean());
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ReclaimedWorkerReusesOnlyIntactCompletedPages(bool corrupt, bool changePolicy)
    {
        var folder = Directory.CreateTempSubdirectory("docmind-resume-");
        try
        {
            using var cancel = new CancellationTokenSource();
            var clock = new ControlledTime(DateTimeOffset.UtcNow);
            var ocr = new InterruptSecondPage(cancel);
            using var factory = Factory(builder => builder.UseSetting("Storage:LocalRoot", folder.FullName)
                .UseSetting("Ingestion:MaxOcrParallelism", "1")
                .ConfigureTestServices(services =>
                {
                    services.RemoveAll<IHostedService>();
                    services.AddSingleton<TimeProvider>(clock);
                    services.AddSingleton<IOcrService>(ocr);
                }));
            using var scope = factory.Services.CreateScope();
            var services = scope.ServiceProvider;
            var tenant = Guid.NewGuid();
            services.GetRequiredService<MutableTenantContext>().Set(tenant, null, "System", true);
            var ingestion = services.GetRequiredService<DocumentIngestionService>();
            var jobs = services.GetRequiredService<IDurableIngestionStore>();
            var store = services.GetRequiredService<IDocumentStore>();
            var bytes = AdaptivePdfTests.TwoHybridPages();
            var upload = await ingestion.EnqueueAsync(new MemoryStream(bytes), "resume.pdf", "application/pdf", bytes.Length, "");
            var job = upload.Job!;
            var lease = (await jobs.ClaimAsync(TimeSpan.FromMinutes(1), job.Id))!;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ingestion.ProcessClaimedJobAsync(lease, null, cancel.Token));
            Assert.Equal(2, ocr.Calls);
            var pausedJob = (await store.GetJobAsync(job.Id))!;
            Assert.Equal(1, pausedJob.ProcessedPages);
            Assert.Equal(2, pausedJob.TotalPages);
            Assert.False((await store.GetAsync(job.DocumentId))!.IsActive);
            if (corrupt)
            {
                var objects = services.GetRequiredService<IObjectStorage>();
                var prefix = DocumentObjectKeys.Figures(tenant, job.DocumentId, lease.LeaseId);
                var image = Assert.Single(await objects.ListKeysAsync(prefix), k => k.EndsWith(".png"));
                await objects.PutAsync(image, new MemoryStream([1, 2]), "image/png");
            }
            if (changePolicy)
                services.GetRequiredService<Microsoft.Extensions.Options.IOptions<DocMind.Infrastructure.Options.IngestionOptions>>()
                    .Value.MinCleanNativeCharsPerPage++;
            clock.Now = clock.Now.AddMinutes(2);
            var db = services.GetRequiredService<DocMindDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE ingestion_jobs SET "LockedUntilUtc" = clock_timestamp() - interval '1 second' WHERE "Id" = {job.Id}
                """);
            var next = (await jobs.ClaimAsync(TimeSpan.FromMinutes(1), job.Id))!;
            await ingestion.ProcessClaimedJobAsync(next, null, default);
            Assert.Equal(corrupt || changePolicy ? 4 : 3, ocr.Calls);
            Assert.Equal(IngestionJobStatus.Ready, (await store.GetJobAsync(job.Id))!.Status);
            var current = await store.GetAsync(job.DocumentId);
            Assert.Equal(next.LeaseId, current!.AssetAttemptId);
            var storage = services.GetRequiredService<IObjectStorage>();
            var cleanup = DocumentObjectKeys.Prefix(tenant, job.DocumentId);
            Assert.Empty(await storage.ListKeysAsync(cleanup + "checkpoints/"));
            Assert.Empty(await storage.ListKeysAsync(DocumentObjectKeys.Figures(tenant, job.DocumentId, lease.LeaseId)));
            var published = await storage.ListKeysAsync(DocumentObjectKeys.Figures(tenant, job.DocumentId, next.LeaseId));
            Assert.Equal(2, published.Count(k => k.EndsWith("/manifest.json")));
            var first = Assert.Single(published, k => k.Contains("/page-1/") && k.EndsWith(".png"));
            Assert.True((await storage.GetInfoAsync(first))!.Length > 2);
            var completedJob = (await store.GetJobAsync(job.Id))!;
            Assert.Equal(new[] { 1, 2 }, JsonSerializer.Deserialize<PdfRouteSummary>(completedJob.RouteSummaryJson!)!.ReviewPages);
            await storage.PutAsync(current.OriginalObjectKey!, new MemoryStream(new byte[bytes.Length]), "application/pdf");
            await Assert.ThrowsAsync<DocumentVersionConflictException>(() => ingestion.ReprocessAsync(current, default));
            Assert.True(Assert.Single(await store.ListAsync(job.NotebookId)).IsActive);
        }
        finally { folder.Delete(true); }
    }

    private sealed class InterruptSecondPage(CancellationTokenSource cancellation) : IOcrService
    {
        public int Calls;
        public Task<OcrResult> ExtractMarkdownAsync(byte[] imageBytes, string mimeType,
            string contextHint, CancellationToken ct = default)
        {
            if (++Calls == 2) cancellation.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new OcrResult("Synthetic figure", 0.6));
        }
    }

    [Fact]
    public async Task ReconciliationQueuesAnAcknowledgedObjectAndAbandonsAMissingOne()
    {
        var folder = Directory.CreateTempSubdirectory("docmind-reconcile-test-");
        try
        {
            using var factory = Factory(builder => builder.UseSetting("Storage:LocalRoot", folder.FullName)
                .ConfigureTestServices(services => services.RemoveAll<IHostedService>()));
            using var scope = factory.Services.CreateScope();
            var services = scope.ServiceProvider;
            var tenant = Guid.NewGuid();
            services.GetRequiredService<MutableTenantContext>().Set(tenant, null, "System", true);
            var docs = services.GetRequiredService<IDocumentStore>();
            var jobs = services.GetRequiredService<IDurableIngestionStore>();
            var storage = services.GetRequiredService<IObjectStorage>();
            var ingestion = services.GetRequiredService<DocumentIngestionService>();
            var notebook = await docs.EnsureDefaultNotebookAsync();

            foreach (var stored in new[] { true, false })
            {
                var bytes = Encoding.UTF8.GetBytes(stored ? "Acknowledged upload" : "Missing upload");
                var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                var doc = new KnowledgeDocument
                {
                    TenantId = tenant, NotebookId = notebook.Id, FileName = $"{stored}.txt", ContentType = "text/plain",
                    ContentHash = hash, FileSizeBytes = bytes.Length, LogicalDocKey = $"{stored}.TXT",
                    Status = DocumentStatus.Processing, IsActive = false
                };
                doc.OriginalObjectKey = DocumentObjectKeys.Original(tenant, doc.Id);
                var job = new IngestionJob
                {
                    TenantId = tenant, NotebookId = notebook.Id, DocumentId = doc.Id, FileName = doc.FileName,
                    ContentType = doc.ContentType, ContentHash = hash, FileSizeBytes = bytes.Length,
                    StagingPath = "", Status = IngestionJobStatus.Uploading
                };
                await jobs.ReserveUploadAsync(doc, job, null, null);
                if (stored)
                {
                    using var content = new MemoryStream(bytes);
                    await storage.PutAsync(doc.OriginalObjectKey, content, "text/plain", hash);
                }

                await ingestion.ReconcileUploadAsync(job, CancellationToken.None);
                Assert.Equal(stored ? IngestionJobStatus.Queued : IngestionJobStatus.Failed, (await docs.GetJobAsync(job.Id))!.Status);
                Assert.Equal(!stored, (await jobs.ListObjectDeletionsAsync()).Any(intent => intent.DocumentId == doc.Id));
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [PostgresFact]
    public async Task PostgresReplicasClaimOnceAndOlderVersionCannotReplaceNewerVersion()
    {
        var database = $"docmind_durable_{Guid.NewGuid():N}";
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("DOCMIND_TEST_POSTGRES")) { Pooling = false };
        await using var admin = new NpgsqlConnection(settings.ConnectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {database}", admin))
            await create.ExecuteNonQueryAsync();

        try
        {
            settings.Database = database;
            var options = new DbContextOptionsBuilder<DocMindDbContext>()
                .UseNpgsql(settings.ConnectionString, postgres => postgres.UseVector()).Options;
            var tenant = SetTenant(Guid.NewGuid());
            await using var db = new DocMindDbContext(options, tenant);
            const string previous = "20261222000500_AddStructuredSpreadsheetRows";
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(previous);
            var notebookId = Guid.NewGuid();
            var ledgerIds = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO notebooks ("Id", "TenantId", "Title", "CreatedAtUtc")
                VALUES ({notebookId}, {tenant.TenantId}, {"Migration fixture"}, {DateTimeOffset.UtcNow})
                """);
            for (var i = 0; i < ledgerIds.Length; i++)
            {
                var name = i == 0 ? "Ledger.xml" : "ledger.xml";
                var status = i == 2 ? DocumentStatus.Processing : DocumentStatus.Indexed;
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO documents ("Id", "TenantId", "NotebookId", "FileName", "ContentType", "ContentHash",
                        "FileSizeBytes", "Status", "IsSelected", "ChunkCount", "CreatedAtUtc")
                    VALUES ({ledgerIds[i]}, {tenant.TenantId}, {notebookId}, {name}, {"application/xml"},
                        {Guid.NewGuid().ToString("N")}, {12L}, {(int)status}, true, 0, {DateTimeOffset.UtcNow.AddSeconds(i)})
                    """);
            }
            await migrator.MigrateAsync();
            var store = new PostgresDocumentStore(db, tenant);
            var notebook = Assert.IsType<Notebook>(await store.GetNotebookAsync(notebookId));
            var existing = await store.ListAsync(notebookId);
            Assert.Equal(ledgerIds[1], Assert.Single(existing, doc => doc.IsActive).Id);
            Assert.Equal(new[] { 1, 2, 3 }, existing.OrderBy(doc => doc.Version).Select(doc => doc.Version));
            Assert.All(existing, doc => Assert.Equal("LEDGER.XML", doc.LogicalDocKey));

            var (first, one) = await ReserveAsync(store, tenant.TenantId, notebook.Id, "hash-v1");
            Assert.True(await store.PublishUploadAsync(one.Id));
            AddEvidence(first, "Annual allowance is forty");
            var contenders = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
            {
                await using var peer = new DocMindDbContext(options, tenant);
                return await new PostgresDocumentStore(peer, tenant).ClaimAsync(TimeSpan.FromSeconds(30), one.Id);
            }));
            var winner = Assert.Single(contenders.OfType<IngestionLease>());
            Assert.True(await store.FinalizeAsync(winner, first));

            var (second, two) = await ReserveAsync(store, tenant.TenantId, notebook.Id, "hash-v2");
            AddEvidence(second, "Annual allowance is eighty");
            Assert.True(await store.PublishUploadAsync(two.Id));
            var stale = Assert.IsType<IngestionLease>(await store.ClaimAsync(TimeSpan.FromSeconds(30), two.Id));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE ingestion_jobs SET "LockedUntilUtc" = clock_timestamp() - interval '1 second' WHERE "Id" = {two.Id}
                """);
            var recovered = Assert.IsType<IngestionLease>(await store.ClaimAsync(TimeSpan.FromSeconds(30), two.Id));
            Assert.False(await store.SaveProgressAsync(stale, new PageProgress(1, 2, "{}"), "{}"));
            Assert.True(await store.SaveProgressAsync(recovered, new PageProgress(1, 2, "{}"), "{}"));
            Assert.False(await store.FinalizeAsync(stale, second));
            Assert.False(await store.RenewAsync(stale, TimeSpan.FromSeconds(30)));
            Assert.True((await store.GetAsync(first.Id))!.IsActive);

            var (third, three) = await ReserveAsync(store, tenant.TenantId, notebook.Id, "hash-v3");
            AddEvidence(third, "Annual allowance is ninety");
            Assert.True(await store.PublishUploadAsync(three.Id));
            var release = Assert.IsType<IngestionLease>(await store.ClaimAsync(TimeSpan.FromSeconds(30), three.Id));
            Assert.True(await store.FinalizeAsync(release, third));
            Assert.True(await store.FinalizeAsync(recovered, second));
            Assert.True((await store.GetAsync(third.Id))!.IsActive);
            Assert.False((await store.GetAsync(second.Id))!.IsActive);
            Assert.False((await store.GetAsync(first.Id))!.IsActive);
            var completed = (await store.GetJobAsync(two.Id))!;
            Assert.Equal(2, completed.Attempts);
            Assert.Equal(1, completed.ProcessedPages);
            Assert.Null(completed.CheckpointJson);
            var vector = new float[1536];
            vector[0] = 1;
            Assert.Equal(third.Id, Assert.Single(await store.HybridSearchAsync("annual allowance", vector, 5, notebookId: notebookId)).DocumentId);
            Assert.Empty(await store.HybridSearchAsync("annual allowance", vector, 5, documentIds: [first.Id]));
            Assert.Equal(third.Id, Assert.Single(await store.GetChunksByNotebookAsync(notebookId)).DocumentId);
            await migrator.MigrateAsync(previous);
            await migrator.MigrateAsync();
            Assert.Equal(6, (await store.ListAsync(notebookId)).Count);

        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP DATABASE {database} WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static void AddEvidence(KnowledgeDocument doc, string content)
    {
        doc.Chunks.Add(new DocumentChunk { DocumentId = doc.Id, Content = content, TokenEstimate = 5 });
        doc.ChunkCount = 1;
    }

    private static async Task VerifyContentRoutesAsync(WebApplicationFactory<Program> factory)
    {
        using var owner = TenantClient(factory);
        using var outsider = TenantClient(factory);
        var bytes = IngestionSecurityTests.CreateHybridPdf();
        var upload = await UploadAsync(owner, "source.pdf", bytes, "application/pdf");
        await WaitForJobAsync(owner, upload.JobId, "Ready");

        var status = await owner.GetFromJsonAsync<JsonElement>($"/api/jobs/{upload.JobId}");
        Assert.Equal(1, status.GetProperty("processedPages").GetInt32());
        Assert.Equal(1, status.GetProperty("totalPages").GetInt32());
        Assert.Equal(1, status.GetProperty("routes").GetProperty("hybrid").GetInt32());
        Assert.False(status.TryGetProperty("checkpointJson", out _));
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync($"/api/jobs/{upload.JobId}")).StatusCode);

        var path = $"/api/documents/{upload.Id}/content";
        using var original = await owner.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, original.StatusCode);
        Assert.Equal("application/pdf", original.Content.Headers.ContentType?.MediaType);
        Assert.Equal(bytes, await original.Content.ReadAsByteArrayAsync());
        using var rangeRequest = new HttpRequestMessage(HttpMethod.Get, path);
        rangeRequest.Headers.Range = new RangeHeaderValue(0, 7);
        using var range = await owner.SendAsync(rangeRequest);
        Assert.Equal(HttpStatusCode.PartialContent, range.StatusCode);
        Assert.Equal(bytes[..8], await range.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync(path)).StatusCode);

        var chunks = await owner.GetFromJsonAsync<JsonElement>($"/api/documents/{upload.Id}/chunks");
        var figure = Assert.Single(chunks.EnumerateArray(), chunk => chunk.GetProperty("isOcr").GetBoolean());
        var assetUrl = figure.GetProperty("sourceMeta").GetProperty("figureUrl").GetString();
        Assert.Contains("/assets/", assetUrl);
        using var image = await owner.GetAsync(assetUrl);
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);
        Assert.Equal(new byte[] { 137, 80, 78, 71 }, (await image.Content.ReadAsByteArrayAsync())[..4]);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync(assetUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"/api/documents/{upload.Id}/assets/placeholder.png")).StatusCode);

        var legacyImageUrl = $"/api/documents/{upload.Id}/pages/1/images/1";
        using var legacyImage = await owner.GetAsync(legacyImageUrl);
        Assert.Equal(HttpStatusCode.OK, legacyImage.StatusCode);
        Assert.Equal("image/png", legacyImage.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", Assert.Single(legacyImage.Headers.GetValues("X-Content-Type-Options")));
        Assert.True(legacyImage.Headers.CacheControl is { Private: true, NoStore: true });
        Assert.Equal(await image.Content.ReadAsByteArrayAsync(), await legacyImage.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync(legacyImageUrl)).StatusCode);

        var retry = $"/api/documents/{upload.Id}/reprocess";
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.PostAsync(retry, null)).StatusCode);
        using var response = await owner.PostAsync(retry, null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var replacement = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.NotEqual(upload.Id, replacement.GetProperty("id").GetGuid());
        Assert.Equal(2, replacement.GetProperty("version").GetInt32());
        await WaitForJobAsync(owner, replacement.GetProperty("jobId").GetGuid(), "Ready");
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsync(retry, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/api/documents/{upload.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(assetUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(legacyImageUrl)).StatusCode);
    }

    private static async Task<(KnowledgeDocument Doc, IngestionJob Job)> ReserveAsync(IDurableIngestionStore store,
        Guid tenant, Guid notebook, string hash)
    {
        var doc = new KnowledgeDocument
        {
            TenantId = tenant, NotebookId = notebook, FileName = "policy.md", ContentType = "text/markdown",
            ContentHash = hash, Status = DocumentStatus.Processing, LogicalDocKey = "POLICY.MD", IsActive = false
        };
        var job = new IngestionJob
        {
            TenantId = tenant, NotebookId = notebook, DocumentId = doc.Id, FileName = doc.FileName,
            ContentType = doc.ContentType, ContentHash = hash, StagingPath = "", Status = IngestionJobStatus.Uploading
        };
        var result = await store.ReserveUploadAsync(doc, job, null, null);
        return (result.Document, result.Job!);
    }

    private static WebApplicationFactory<Program> Factory(Action<IWebHostBuilder> configure)
        => new EnforcedAuthWebFactory().WithWebHostBuilder(configure);

    private static HttpClient TenantClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        var auth = factory.Services.GetRequiredService<AuthTokenService>();
        var token = auth.CreateSignedToken(new AuthClaimPayload(null, Guid.NewGuid(), "Recruiter", "Fixture", DateTimeOffset.UtcNow.AddHours(1)));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static MutableTenantContext SetTenant(Guid tenant)
    {
        var context = new MutableTenantContext();
        context.Set(tenant, null, "Recruiter", true);
        return context;
    }

    private static async Task<(Guid Id, Guid JobId, Guid NotebookId)> UploadAsync(
        HttpClient api, string name, byte[] bytes, string mime)
    {
        using var form = new MultipartFormDataContent();
        using var data = new ByteArrayContent(bytes);
        data.Headers.ContentType = new MediaTypeHeaderValue(mime);
        form.Add(data, "file", name);
        using var upload = await api.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var response = await upload.Content.ReadFromJsonAsync<JsonElement>();
        return (response.GetProperty("id").GetGuid(), response.GetProperty("jobId").GetGuid(), response.GetProperty("notebookId").GetGuid());
    }

    private static async Task WaitForJobAsync(HttpClient api, Guid id, string expected)
    {
        for (var i = 0; i < 40; i++)
        {
            var json = await api.GetFromJsonAsync<JsonElement>($"/api/jobs/{id}");
            var status = json.GetProperty("status").GetString();
            if (status is "Ready" or "Failed")
            {
                Assert.True(status == expected, json.ToString());
                return;
            }
            await Task.Delay(80);
        }
        throw new TimeoutException($"Timed out waiting for ingestion job {id}.");
    }

    [PostgresFact]
    public async Task ClaimAsync_DeadLettersExpiredJobsAtMaxAttempts_SoPoisonPillCannotLoopForever()
    {
        using var testDb = TestPostgresDatabase.Create();
        var tenantId = Guid.NewGuid();
        var services = new ServiceCollection();
        services.AddScoped<MutableTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MutableTenantContext>());
        TestPostgresDatabase.AddPostgresStores(services, testDb.ConnectionString);
        await using var sp = services.BuildServiceProvider();

        Guid jobId;
        using (var scope = sp.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<MutableTenantContext>().Set(tenantId, null, "Admin", true);
            var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
            var durable = scope.ServiceProvider.GetRequiredService<IDurableIngestionStore>();
            var nb = new Notebook { Id = Guid.NewGuid(), TenantId = tenantId, Title = "DeadLetter" };
            await store.SaveNotebookAsync(nb);
            var doc = new KnowledgeDocument
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                NotebookId = nb.Id,
                FileName = "poison.pdf",
                ContentType = "application/pdf",
                ContentHash = "poison-hash",
                Status = DocumentStatus.Processing
            };
            await store.SaveAsync(doc);
            var job = new IngestionJob
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                NotebookId = nb.Id,
                DocumentId = doc.Id,
                FileName = "poison.pdf",
                ContentType = "application/pdf",
                ContentHash = "poison-hash",
                StagingPath = string.Empty,
                FileSizeBytes = 10,
                Status = IngestionJobStatus.Queued
            };
            await store.SaveJobAsync(job);
            jobId = job.Id;

            for (var attempt = 0; attempt < 5; attempt++)
            {
                var lease = await durable.ClaimAsync(TimeSpan.FromMilliseconds(1), jobId);
                Assert.NotNull(lease);
                await Task.Delay(15);
            }

            // 6th claim must dead-letter the poison job and return null.
            var sixth = await durable.ClaimAsync(TimeSpan.FromSeconds(30), jobId);
            Assert.Null(sixth);
            var dead = await store.GetJobAsync(jobId);
            Assert.NotNull(dead);
            Assert.Equal(IngestionJobStatus.Failed, dead!.Status);
        }
    }

    private sealed class ControlledTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}

public sealed class MinioFactAttribute : FactAttribute
{
    public MinioFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOCMIND_TEST_MINIO")))
            Skip = "Set DOCMIND_TEST_MINIO and AWS test credentials for a disposable MinIO server.";
    }
}
