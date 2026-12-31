using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Sync;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocMind.IntegrationTests;

public sealed class ExternalUrlSyncTests
{
    [PostgresFact]
    public async Task SyncUrl_BlocksDirectAndRedirectHopSsrfToInternalNetworks()
    {
        var contactedUris = new ConcurrentBag<string>();
        var fakeHttp = new StubHttpClientFactory(new MapHttpHandler(req =>
        {
            contactedUris.Add(req.RequestUri!.ToString());
            if (req.RequestUri.ToString() == "https://docs.public.example/redirect-internal")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("http://169.254.169.254/latest/meta-data/");
                return redirect;
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><body>OK</body></html>", Encoding.UTF8, "text/html")
            };
        }));

        using var factory = new DocMindWebFactory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IDnsHostResolver>();
                services.RemoveAll<IExternalUrlFetcher>();
                var dns = new StubDnsResolver(host => host == "docs.public.example"
                    ? [IPAddress.Parse("93.184.216.34")]
                    : [IPAddress.Loopback]);
                services.AddSingleton<IDnsHostResolver>(dns);
                services.AddSingleton<IExternalUrlFetcher>(new SafeExternalHttpFetcher(fakeHttp, dns));
            });
        });
        using var client = factory.CreateClient();

        // 1. Direct loopback blocked
        var loopbackRes = await client.PostAsJsonAsync("/api/sync/url", new { url = "http://127.0.0.1:8080/internal-admin" });
        Assert.Equal(HttpStatusCode.BadRequest, loopbackRes.StatusCode);
        Assert.Equal("ssrf_blocked", (await loopbackRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        // 2. Direct cloud metadata IP blocked
        var metadataRes = await client.PostAsJsonAsync("/api/sync/url", new { url = "http://169.254.169.254/latest/meta-data/" });
        Assert.Equal(HttpStatusCode.BadRequest, metadataRes.StatusCode);
        Assert.Equal("ssrf_blocked", (await metadataRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        // 3. Public URL redirecting to cloud metadata IP must be blocked on redirect hop BEFORE connecting!
        var redirectRes = await client.PostAsJsonAsync("/api/sync/url", new { url = "https://docs.public.example/redirect-internal" });
        Assert.Equal(HttpStatusCode.BadRequest, redirectRes.StatusCode);
        Assert.Equal("ssrf_blocked", (await redirectRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.DoesNotContain(contactedUris, u => u.Contains("169.254.169.254", StringComparison.Ordinal));
    }

    [PostgresFact]
    public async Task SyncUrl_IsIdempotentOnUnchangedContent_AndDistinguishesRevoked403FromRemoved404()
    {
        var routes = new ConcurrentDictionary<string, (int Status, string Body)>(StringComparer.Ordinal)
        {
            ["https://docs.public.example/guide"] = (200, "<html><body><h1>Guide</h1><p>Unique Sync Token ALPHA-SYNC-77</p></body></html>"),
            ["https://docs.public.example/gone"] = (200, "<html><body><p>Temporary page</p></body></html>")
        };

        using var factory = CreateFactoryWithFetcher(routes);
        using var client = factory.CreateClient();

        // Sync #1: creates document v1
        var sync1 = await (await client.PostAsJsonAsync("/api/sync/url", new
        {
            url = "https://docs.public.example/guide",
            syncIntervalMinutes = 720,
            retentionDays = 14
        })).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Active", sync1.GetProperty("status").GetString());
        Assert.Equal(720, sync1.GetProperty("syncIntervalMinutes").GetInt32());
        Assert.Equal(14, sync1.GetProperty("retentionDays").GetInt32());
        var item1 = Assert.Single(sync1.GetProperty("items").EnumerateArray());
        Assert.False(item1.GetProperty("deduplicated").GetBoolean());
        Assert.Equal(1, item1.GetProperty("contentVersion").GetInt32());
        var docId1 = item1.GetProperty("documentId").GetGuid();

        // Sync #2 with identical content: deduplicated, zero duplicate documents
        var sync2 = await (await client.PostAsJsonAsync("/api/sync/url", new
        {
            url = "https://docs.public.example/guide"
        })).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        var item2 = Assert.Single(sync2.GetProperty("items").EnumerateArray());
        Assert.True(item2.GetProperty("deduplicated").GetBoolean());
        Assert.Equal(docId1, item2.GetProperty("documentId").GetGuid());
        Assert.Equal(1, item2.GetProperty("contentVersion").GetInt32());
        var docsAfter2 = await client.GetFromJsonAsync<JsonElement[]>("/api/documents");
        Assert.Single(docsAfter2!);

        // Sync #3: upstream revokes access (403 Forbidden) -> AccessRevoked + immediately unsearchable
        routes["https://docs.public.example/guide"] = (403, "Forbidden");
        var syncRevoked = await (await client.PostAsJsonAsync("/api/sync/url", new
        {
            url = "https://docs.public.example/guide"
        })).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("AccessRevoked", syncRevoked.GetProperty("status").GetString());
        var docsAfterRevoke = await client.GetFromJsonAsync<JsonElement[]>("/api/documents");
        Assert.Empty(docsAfterRevoke!);

        // Distinct 404 Removed semantics
        await (await client.PostAsJsonAsync("/api/sync/url", new { url = "https://docs.public.example/gone" })).EnsureSuccessStatusCode().Content.ReadAsStringAsync();
        routes["https://docs.public.example/gone"] = (404, "Not Found");
        var syncRemoved = await (await client.PostAsJsonAsync("/api/sync/url", new
        {
            url = "https://docs.public.example/gone"
        })).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Removed", syncRemoved.GetProperty("status").GetString());
    }

    [PostgresFact]
    public async Task SyncSitemap_ResumesFromCheckpoint_AndNeverInfersDeletionFromPartialCrawl()
    {
        const string sitemapXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">
              <url><loc>https://docs.public.example/p1</loc></url>
              <url><loc>https://docs.public.example/p2</loc></url>
              <url><loc>https://docs.public.example/p3</loc></url>
            </urlset>
            """;
        var routes = new ConcurrentDictionary<string, (int Status, string Body)>(StringComparer.Ordinal)
        {
            ["https://docs.public.example/sitemap.xml"] = (200, sitemapXml),
            ["https://docs.public.example/p1"] = (200, "<html><body>Page 1 content</body></html>"),
            ["https://docs.public.example/p2"] = (200, "<html><body>Page 2 content</body></html>"),
            ["https://docs.public.example/p3"] = (200, "<html><body>Page 3 content</body></html>")
        };

        using var factory = CreateFactoryWithFetcher(routes);
        using var client = factory.CreateClient();

        // Run 1: partial crawl (maxItems = 2 of 3) -> Partial status with checkpoint at p2, zero inferred deletions
        var run1 = await (await client.PostAsJsonAsync("/api/sync/sitemap", new
        {
            sitemapUrl = "https://docs.public.example/sitemap.xml",
            maxItems = 2
        })).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Partial", run1.GetProperty("status").GetString());
        Assert.Equal("https://docs.public.example/p2", run1.GetProperty("checkpointUrl").GetString());
        Assert.Equal(2, run1.GetProperty("items").GetArrayLength());

        // Run 2: resumes strictly from checkpoint -> processes only p3 and completes Active
        var run2 = await (await client.PostAsJsonAsync("/api/sync/sitemap", new
        {
            sitemapUrl = "https://docs.public.example/sitemap.xml",
            maxItems = 2
        })).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Active", run2.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, run2.GetProperty("checkpointUrl").ValueKind);
        var resumedItem = Assert.Single(run2.GetProperty("items").EnumerateArray());
        Assert.Equal("https://docs.public.example/p3", resumedItem.GetProperty("url").GetString());

        var docs = await client.GetFromJsonAsync<JsonElement[]>("/api/documents");
        Assert.Equal(3, docs!.Length);

        var sources = await client.GetFromJsonAsync<JsonElement[]>("/api/sync/sources");
        var source = Assert.Single(sources!);
        Assert.Equal("Sitemap", source.GetProperty("kind").GetString());
        Assert.Equal(3, source.GetProperty("items").GetArrayLength());
    }

    private static Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> CreateFactoryWithFetcher(
        ConcurrentDictionary<string, (int Status, string Body)> routes)
        => new DocMindWebFactory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IDnsHostResolver>();
                services.RemoveAll<IExternalUrlFetcher>();
                var dns = new StubDnsResolver(_ => [IPAddress.Parse("93.184.216.34")]);
                var http = new StubHttpClientFactory(new MapHttpHandler(req =>
                {
                    var key = req.RequestUri!.ToString();
                    if (!routes.TryGetValue(key, out var entry))
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    var mediaType = key.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ? "application/xml" : "text/html";
                    return new HttpResponseMessage((HttpStatusCode)entry.Status)
                    {
                        Content = new StringContent(entry.Body, Encoding.UTF8, mediaType)
                    };
                }));
                services.AddSingleton<IDnsHostResolver>(dns);
                services.AddSingleton<IExternalUrlFetcher>(new SafeExternalHttpFetcher(http, dns));
            });
        });

    private sealed class StubDnsResolver(Func<string, IPAddress[]> resolve) : IDnsHostResolver
    {
        public Task<IPAddress[]> ResolveAddressesAsync(string host, CancellationToken ct = default)
            => Task.FromResult(resolve(host));
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class MapHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
