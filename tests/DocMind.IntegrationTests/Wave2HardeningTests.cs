using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocMind.Api.Security;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Options;
using DocMind.Infrastructure.Parsing;
using DocMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DocMind.IntegrationTests;

public sealed class Wave2HardeningTests
{
    [Fact]
    public async Task UploadValidator_XmlWithExcessiveLeadingWhitespace_RejectedAt4KiBCap()
    {
        var xmlBytes = Encoding.UTF8.GetBytes(new string(' ', 6000) + "<root><item>ok</item></root>");
        await using var stream = new MemoryStream(xmlBytes);
        IFormFile file = new FormFile(stream, 0, xmlBytes.Length, "file", "padded.xml");

        var (isValid, _) = await UploadValidator.ValidateAsync(file, CancellationToken.None);

        Assert.False(isValid);
    }

    [Fact]
    public async Task SpreadsheetDocumentParser_CsvExceedingMaxSpreadsheetRows_ThrowsInvalidData()
    {
        var sb = new StringBuilder("Id,Amount\n");
        for (var i = 1; i <= 25_005; i++)
            sb.Append(i).Append(",10\n");

        var parser = new SpreadsheetDocumentParser();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(sb.ToString()));

        await Assert.ThrowsAsync<InvalidDataException>(() => parser.ParseAsync(stream, "huge.csv", CancellationToken.None));
    }

    [Fact]
    public async Task CachingEmbeddingGenerator_Retries429EvenWhenCacheDisabled()
    {
        var inner = new Flaky429EmbeddingGenerator(failuresBeforeSuccess: 2);
        var generator = new CachingEmbeddingGenerator(
            inner,
            new DummyTenantContext(),
            new NoopEmbeddingCacheStore(),
            Options.Create(new EmbeddingOptions { CacheEnabled = false }),
            TimeProvider.System,
            logger: null,
            _ => ValueTask.FromResult(("OpenAI", "text-embedding-3-small", 1536, false)));

        var result = await generator.GenerateAsync(["retry me when cache is disabled"]);

        Assert.Single(result);
        Assert.Equal(3, inner.Calls);
    }

    [Fact]
    public async Task HttpCrossEncoderReranker_CapsConcurrentRequestsAtConfiguredLimit()
    {
        var handler = new ConcurrencyTrackingHandler(delayMs: 80);
        var reranker = new HttpCrossEncoderReranker(
            new StaticHttpClientFactory(handler),
            new Uri("http://127.0.0.1:8081/rerank"),
            "tei",
            null,
            null,
            timeoutMs: 5000,
            minScore: null);

        var candidate = new RetrievalResult(Guid.NewGuid(), Guid.NewGuid(), "a.pdf", 0, "hello", null, 1, 0.5, 0.5, 0.5);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => reranker.RerankAsync("hello", [candidate], 1)));

        Assert.True(handler.MaxObservedConcurrency <= 4,
            $"Expected max concurrency <= 4 matching TEI --max-batch-requests 4, got {handler.MaxObservedConcurrency}.");
    }

    [PostgresFact]
    public async Task AdminSettingsReset_RequiresConfirmReindex_WhenMismatchedDocsExist_AndReturns400()
    {
        using var root = new DocMindWebFactory();
        using var client = root.CreateClient();

        using (var form = new MultipartFormDataContent())
        using (var content = new ByteArrayContent(Encoding.UTF8.GetBytes("# Reset Guard\n\nIndexed under alternate vector space.")))
        {
            content.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
            form.Add(content, "file", "reset-guard.md");
            var upload = await client.PostAsync("/api/documents", form);
            Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
            var body = await upload.Content.ReadFromJsonAsync<JsonElement>();
            var docId = body.GetProperty("id").GetGuid();
            var jobId = body.GetProperty("jobId").GetString()!;
            for (var i = 0; i < 60; i++)
            {
                var job = await client.GetFromJsonAsync<JsonElement>($"/api/jobs/{jobId}");
                if (job.GetProperty("status").GetString() == "Ready") break;
                await Task.Delay(50);
            }

            await using var scope = root.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            await db.Documents.IgnoreQueryFilters()
                .Where(d => d.Id == docId)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.EmbeddingSignature, "OpenAI:text-embedding-3-small:1536"));
            var settings = await db.SystemSettings.FirstOrDefaultAsync(x => x.Id == SystemSettings.SingletonId);
            if (settings is null)
            {
                settings = new SystemSettings { Id = SystemSettings.SingletonId };
                db.SystemSettings.Add(settings);
            }
            settings.ActiveEmbeddingSignature = "OpenAI:text-embedding-3-small:1536";
            await db.SaveChangesAsync();
            scope.ServiceProvider.GetRequiredService<ISystemSettingsProvider>().Invalidate();
        }

        var blocked = await client.PostAsync("/api/admin/settings/reset", null);
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);

        var allowed = await client.PostAsJsonAsync("/api/admin/settings/reset", new { confirmReindex = true });
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [PostgresFact]
    public async Task ReindexChunk_BlocksMixedEmbeddingSignature_AndReplacePageRejectsSoftDeletedDoc()
    {
        using var root = new DocMindWebFactory();
        using var scope = root.Services.CreateAsyncScope();
        var ingestion = scope.ServiceProvider.GetRequiredService<DocumentIngestionService>();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();

        var bytes = Encoding.UTF8.GetBytes("# Heading\n\nNội dung tiếng Việt cần đánh chỉ mục lại.");
        var doc = (await ingestion.IngestAsync(new MemoryStream(bytes), "vi-reindex.md", "text/markdown", bytes.Length)).Document;
        var chunk = Assert.Single(await store.ListChunksByDocumentAsync(doc.Id));

        // Simulate document indexed under a different embedding space
        await db.Documents.IgnoreQueryFilters()
            .Where(d => d.Id == doc.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.EmbeddingSignature, "OpenAI:text-embedding-3-small:1536"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ingestion.ReindexChunkAsync(chunk.Id, "Cập nhật nội dung", true));

        // Restore matching signature -> ReindexChunk succeeds and computes Vietnamese EstimateTokens
        await db.Documents.IgnoreQueryFilters()
            .Where(d => d.Id == doc.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.EmbeddingSignature, "Mock:Mock:1536"));

        var updated = await ingestion.ReindexChunkAsync(chunk.Id, "Hợp đồng lao động xác định thời hạn", true);
        Assert.NotNull(updated);
        Assert.Equal(EmbeddingBatchExecutor.EstimateTokens("Hợp đồng lao động xác định thời hạn"), updated!.TokenEstimate);

        // Soft-delete document -> ReplacePageChunksAsync must refuse mutation
        await db.Documents.IgnoreQueryFilters()
            .Where(d => d.Id == doc.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.DeletedFromWorkspaceAtUtc, DateTimeOffset.UtcNow));

        var pageChunkStore = scope.ServiceProvider.GetRequiredService<IPageChunkStore>();
        var replaced = await pageChunkStore.ReplacePageChunksAsync(doc.Id, 1, []);
        Assert.Null(replaced);
    }

    [Fact]
    public void StudioAudioCache_EvictTenant_RemovesOnlyTargetTenant()
    {
        var cache = new StudioAudioCache();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var audioA = Guid.NewGuid();
        var audioB = Guid.NewGuid();
        cache.Set(tenantA, audioA, [1, 2, 3]);
        cache.Set(tenantB, audioB, [4, 5, 6]);

        var removed = cache.EvictTenant(tenantA);

        Assert.Equal(1, removed);
        Assert.Null(cache.Get(tenantA, audioA));
        Assert.Equal(new byte[] { 4, 5, 6 }, cache.Get(tenantB, audioB));
    }

    private sealed class Flaky429EmbeddingGenerator(int failuresBeforeSuccess) : IEmbeddingGenerator<string, Embedding<float>>
    {
        public int Calls { get; private set; }
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Calls <= failuresBeforeSuccess)
                throw new HttpRequestException("rate limited", null, HttpStatusCode.TooManyRequests);
            var list = new GeneratedEmbeddings<Embedding<float>>();
            foreach (var _ in values)
                list.Add(new Embedding<float>(new float[1536]));
            return Task.FromResult(list);
        }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class DummyTenantContext : ITenantContext
    {
        public Guid TenantId => Guid.Parse("11111111-1111-1111-1111-111111111111");
        public Guid? AccountId => null;
        public string Role => "Admin";
        public bool IsAdmin => true;
        public bool IsAuthenticated => true;
    }

    private sealed class NoopEmbeddingCacheStore : IEmbeddingCacheStore
    {
        public Task<IReadOnlyDictionary<string, float[]>> GetManyAsync(Guid tenantId, IReadOnlyCollection<string> textHashes, string provider, string model, int dimensions, DateTimeOffset minLastAccessedUtc, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyDictionary<string, float[]>>(new Dictionary<string, float[]>());
        public Task SetManyAsync(Guid tenantId, IReadOnlyList<EmbeddingCacheEntry> entries, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> PruneExpiredAsync(Guid tenantId, DateTimeOffset expiredBeforeUtc, CancellationToken ct = default) => Task.FromResult(0);
    }

    private sealed class StaticHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ConcurrencyTrackingHandler(int delayMs) : HttpMessageHandler
    {
        private int _inFlight;
        private int _maxObserved;
        public int MaxObservedConcurrency => Volatile.Read(ref _maxObserved);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var current = Interlocked.Increment(ref _inFlight);
            while (true)
            {
                var snapshot = Volatile.Read(ref _maxObserved);
                if (current <= snapshot || Interlocked.CompareExchange(ref _maxObserved, current, snapshot) == snapshot)
                    break;
            }
            try
            {
                await Task.Delay(delayMs, cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[{\"index\":0,\"score\":0.9}]", Encoding.UTF8, "application/json")
                };
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }
}
