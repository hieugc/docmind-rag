using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace DocMind.IntegrationTests;

public sealed class EmbeddingCacheTests
{
    [PostgresFact]
    public async Task EmbeddingCache_ReusesTenantScopedVectors_SkipsAcrossTenants_AndHonorsDisableFlag()
    {
        await using var mockEndpoint = await StartFakeOpenAiEmbeddingServerAsync();

        using var cachedFactory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            TestPostgresDatabase.ConfigureWebHost(builder, enforcedAuth: false);
            builder.UseSetting("Ai:Provider", "OpenAI");
            builder.UseSetting("Ai:ApiKey", "sk-test-cache-key");
            builder.UseSetting("Ai:BaseUrl", mockEndpoint.BaseUrl);
            builder.UseSetting("Embedding:Provider", "OpenAI");
            builder.UseSetting("Embedding:ApiKey", "sk-test-cache-key");
            builder.UseSetting("Embedding:BaseUrl", mockEndpoint.BaseUrl);
            builder.UseSetting("Embedding:Model", "text-embedding-3-small");
            builder.UseSetting("Embedding:Dimensions", "1536");
        });

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();

        using (var scope = cachedFactory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<MutableTenantContext>().Set(tenantA, null, "Admin", true);
            var generator = scope.ServiceProvider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();

            var first = await generator.GenerateAsync(["repeated embedding phrase"]);
            Assert.Equal(1, mockEndpoint.RequestCount);

            var second = await generator.GenerateAsync(["repeated embedding phrase"]);
            Assert.Equal(1, mockEndpoint.RequestCount);
            Assert.Equal(first[0].Vector.ToArray(), second[0].Vector.ToArray());

            var batchWithDupes = await generator.GenerateAsync(["repeated embedding phrase", "new cacheable text", "new cacheable text"]);
            Assert.Equal(2, mockEndpoint.RequestCount);
            Assert.Equal(first[0].Vector.ToArray(), batchWithDupes[0].Vector.ToArray());
            Assert.Equal(batchWithDupes[1].Vector.ToArray(), batchWithDupes[2].Vector.ToArray());
        }

        // Cross-tenant query for identical text must NOT hit Tenant A's cached embedding.
        using (var scope = cachedFactory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<MutableTenantContext>().Set(tenantB, null, "Admin", true);
            var generator = scope.ServiceProvider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
            await generator.GenerateAsync(["repeated embedding phrase"]);
            Assert.Equal(3, mockEndpoint.RequestCount);
        }

        // CacheEnabled=false bypasses PostgreSQL lookup/storage.
        using var uncachedFactory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            TestPostgresDatabase.ConfigureWebHost(builder, enforcedAuth: false);
            builder.UseSetting("Ai:Provider", "OpenAI");
            builder.UseSetting("Ai:ApiKey", "sk-test-cache-key");
            builder.UseSetting("Ai:BaseUrl", mockEndpoint.BaseUrl);
            builder.UseSetting("Embedding:Provider", "OpenAI");
            builder.UseSetting("Embedding:ApiKey", "sk-test-cache-key");
            builder.UseSetting("Embedding:BaseUrl", mockEndpoint.BaseUrl);
            builder.UseSetting("Embedding:Model", "text-embedding-3-small");
            builder.UseSetting("Embedding:Dimensions", "1536");
            builder.UseSetting("Embedding:CacheEnabled", "false");
        });

        using (var scope = uncachedFactory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<MutableTenantContext>().Set(tenantA, null, "Admin", true);
            var generator = scope.ServiceProvider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
            await generator.GenerateAsync(["bypass cache text"]);
            await generator.GenerateAsync(["bypass cache text"]);
            Assert.Equal(5, mockEndpoint.RequestCount);
        }

        // Mock provider bypasses cache table completely.
        using var mockFactory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            TestPostgresDatabase.ConfigureWebHost(builder, enforcedAuth: false);
            builder.UseSetting("Ai:Provider", "Mock");
        });
        using (var scope = mockFactory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<MutableTenantContext>().Set(tenantA, null, "Admin", true);
            var generator = scope.ServiceProvider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
            await generator.GenerateAsync(["mock never cached"]);
            var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            Assert.Equal(0, await db.EmbeddingCacheEntries.IgnoreQueryFilters().CountAsync());
        }
    }

    [PostgresFact]
    public async Task EmbeddingCache_ExpiresEntriesAfterTtl_AndTestAiEndpointBypassesCache()
    {
        await using var mockEndpoint = await StartFakeOpenAiEmbeddingServerAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            TestPostgresDatabase.ConfigureWebHost(builder, enforcedAuth: true);
            builder.UseSetting("Ai:Provider", "OpenAI");
            builder.UseSetting("Ai:ApiKey", "sk-test-cache-key");
            builder.UseSetting("Ai:BaseUrl", mockEndpoint.BaseUrl);
            builder.UseSetting("Embedding:Provider", "OpenAI");
            builder.UseSetting("Embedding:ApiKey", "sk-test-cache-key");
            builder.UseSetting("Embedding:BaseUrl", mockEndpoint.BaseUrl);
            builder.UseSetting("Embedding:Model", "text-embedding-3-small");
            builder.UseSetting("Embedding:Dimensions", "1536");
            builder.UseSetting("Embedding:CacheTtlDays", "7");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        });

        var tenant = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<MutableTenantContext>().Set(tenant, null, "Admin", true);
            var generator = scope.ServiceProvider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();

            await generator.GenerateAsync(["ttl phrase"]);
            Assert.Equal(1, mockEndpoint.RequestCount);

            clock.UtcNow = clock.UtcNow.AddDays(3);
            await generator.GenerateAsync(["ttl phrase"]);
            Assert.Equal(1, mockEndpoint.RequestCount);

            clock.UtcNow = clock.UtcNow.AddDays(8);
            await generator.GenerateAsync(["ttl phrase"]);
            Assert.Equal(2, mockEndpoint.RequestCount);
        }

        using var client = factory.CreateClient();
        using var req1 = new HttpRequestMessage(HttpMethod.Post, "/api/admin/settings/test-ai");
        req1.Headers.Add("X-Admin-Key", "test-admin-key");
        var res1 = await client.SendAsync(req1);
        Assert.Equal(HttpStatusCode.OK, res1.StatusCode);

        using var req2 = new HttpRequestMessage(HttpMethod.Post, "/api/admin/settings/test-ai");
        req2.Headers.Add("X-Admin-Key", "test-admin-key");
        var res2 = await client.SendAsync(req2);
        Assert.Equal(HttpStatusCode.OK, res2.StatusCode);

        // Two /test-ai calls must both hit the live upstream embedding endpoint instead of cache.
        Assert.Equal(4, mockEndpoint.RequestCount);
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private static async Task<FakeOpenAiEmbeddingServer> StartFakeOpenAiEmbeddingServerAsync()
    {
        var server = new FakeOpenAiEmbeddingServer();
        await server.StartAsync();
        return server;
    }

    private sealed class FakeOpenAiEmbeddingServer : IAsyncDisposable
    {
        private WebApplication? _app;
        public int RequestCount => _requestCount;
        private int _requestCount;
        public string BaseUrl { get; private set; } = string.Empty;

        public async Task StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            _app = builder.Build();
            _app.MapPost("/v1/embeddings", async (HttpContext ctx) =>
            {
                Interlocked.Increment(ref _requestCount);
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
                var count = doc.RootElement.TryGetProperty("input", out var inputProp) && inputProp.ValueKind == JsonValueKind.Array
                    ? inputProp.GetArrayLength()
                    : 1;
                var vec = Enumerable.Range(0, 1536).Select(i => i == 0 ? 1.0f : 0.0f).ToArray();
                var data = Enumerable.Range(0, count).Select(i => new
                {
                    @object = "embedding",
                    index = i,
                    embedding = vec
                }).ToArray();
                return Results.Ok(new
                {
                    @object = "list",
                    data,
                    model = "text-embedding-3-small",
                    usage = new { prompt_tokens = count * 4, total_tokens = count * 4 }
                });
            });
            await _app.StartAsync();
            var addresses = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
            BaseUrl = addresses.Addresses.First().TrimEnd('/') + "/v1";
        }

        public async ValueTask DisposeAsync()
        {
            if (_app is not null) await _app.DisposeAsync();
        }
    }
}
