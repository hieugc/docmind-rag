using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Sync;
using Microsoft.AspNetCore.Hosting;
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

    [PostgresFact]
    public async Task ExternalSyncWorker_RunsDueSourcesOnly_AndPrunesExpiredNonActiveItems()
    {
        var hitCount = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var routes = new ConcurrentDictionary<string, (int Status, string Body)>(StringComparer.Ordinal)
        {
            ["https://docs.public.example/due"] = (200, "<html><body><p>Version 1 due content</p></body></html>"),
            ["https://docs.public.example/fresh"] = (200, "<html><body><p>Fresh content</p></body></html>"),
            ["https://docs.public.example/expired"] = (200, "<html><body><p>Soon removed</p></body></html>")
        };

        var fakeClock = new AdjustableTimeProvider(new DateTimeOffset(2027, 2, 1, 10, 0, 0, TimeSpan.Zero));
        using var factory = new DocMindWebFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Ingestion:ExternalSyncWorkerEnabled", "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(fakeClock);
                services.RemoveAll<IDnsHostResolver>();
                services.RemoveAll<IExternalUrlFetcher>();
                var dns = new StubDnsResolver(_ => [IPAddress.Parse("93.184.216.34")]);
                var http = new StubHttpClientFactory(new MapHttpHandler(req =>
                {
                    var key = req.RequestUri!.ToString();
                    hitCount.AddOrUpdate(key, 1, (_, c) => c + 1);
                    if (!routes.TryGetValue(key, out var entry))
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    return new HttpResponseMessage((HttpStatusCode)entry.Status)
                    {
                        Content = new StringContent(entry.Body, Encoding.UTF8, "text/html")
                    };
                }));
                services.AddSingleton<IDnsHostResolver>(dns);
                services.AddSingleton<IExternalUrlFetcher>(new SafeExternalHttpFetcher(http, dns));
            });
        });
        using var client = factory.CreateClient();

        // Seed 3 sources: due (interval 60m), fresh (interval 1440m), expired (retention 3d)
        await (await client.PostAsJsonAsync("/api/sync/url", new
        {
            url = "https://docs.public.example/due",
            syncIntervalMinutes = 60,
            retentionDays = 30
        })).EnsureSuccessStatusCode().Content.ReadAsStringAsync();

        await (await client.PostAsJsonAsync("/api/sync/url", new
        {
            url = "https://docs.public.example/fresh",
            syncIntervalMinutes = 1440,
            retentionDays = 30
        })).EnsureSuccessStatusCode().Content.ReadAsStringAsync();

        await (await client.PostAsJsonAsync("/api/sync/url", new
        {
            url = "https://docs.public.example/expired",
            syncIntervalMinutes = 1440,
            retentionDays = 3
        })).EnsureSuccessStatusCode().Content.ReadAsStringAsync();

        // Mark expired source item as Removed (404) at t=0
        routes["https://docs.public.example/expired"] = (404, "Not Found");
        await (await client.PostAsJsonAsync("/api/sync/url", new
        {
            url = "https://docs.public.example/expired"
        })).EnsureSuccessStatusCode().Content.ReadAsStringAsync();

        // Advance clock by 2 hours (due is due; fresh is NOT due; expired is not past 3 days yet)
        routes["https://docs.public.example/due"] = (200, "<html><body><p>Version 2 updated by worker</p></body></html>");
        hitCount.Clear();
        fakeClock.Advance(TimeSpan.FromHours(2));

        var worker = factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .OfType<DocMind.Infrastructure.Services.ExternalSyncWorker>()
            .Single();
        var (synced1, pruned1) = await worker.RunMaintenancePassAsync();
        Assert.Equal(1, synced1);
        Assert.Equal(0, pruned1);
        Assert.Equal(1, hitCount.GetValueOrDefault("https://docs.public.example/due"));
        Assert.Equal(0, hitCount.GetValueOrDefault("https://docs.public.example/fresh"));

        // Verify due source bumped to version 2
        var sourcesAfter1 = await client.GetFromJsonAsync<JsonElement[]>("/api/sync/sources");
        var dueSource = Assert.Single(sourcesAfter1!, s => s.GetProperty("rootUrl").GetString() == "https://docs.public.example/due");
        Assert.Equal(2, Assert.Single(dueSource.GetProperty("items").EnumerateArray()).GetProperty("contentVersion").GetInt32());

        // Advance clock past 3 days -> expired Removed item must be pruned cleanly
        fakeClock.Advance(TimeSpan.FromDays(4));
        var (_, pruned2) = await worker.RunMaintenancePassAsync();
        Assert.Equal(1, pruned2);
        var sourcesAfter2 = await client.GetFromJsonAsync<JsonElement[]>("/api/sync/sources");
        var expiredSource = Assert.Single(sourcesAfter2!, s => s.GetProperty("rootUrl").GetString() == "https://docs.public.example/expired");
        Assert.Empty(expiredSource.GetProperty("items").EnumerateArray());
    }

    [PostgresFact]
    public async Task V4Review_SyncUrl_DistinctQueryUrls_StayTwoActiveDocuments_AndUpdatingOnePreservesOther()
    {
        var routes = new ConcurrentDictionary<string, (int Status, string Body)>(StringComparer.Ordinal)
        {
            ["https://docs.public.example/post?id=1"] = (200, "<html><body>Article one about apples</body></html>"),
            ["https://docs.public.example/post?id=2"] = (200, "<html><body>Article two about pears</body></html>")
        };
        using var factory = CreateFactoryWithFetcher(routes);
        using var client = factory.CreateClient();

        foreach (var url in routes.Keys.Order())
            (await client.PostAsJsonAsync("/api/sync/url", new { url })).EnsureSuccessStatusCode();

        var docs = (await client.GetFromJsonAsync<JsonElement[]>("/api/documents"))!;
        Assert.Equal(2, docs.Count(d => d.GetProperty("isActive").GetBoolean()));

        // Updating ?id=1 must create v2 of ?id=1 while keeping ?id=2 active.
        routes["https://docs.public.example/post?id=1"] = (200, "<html><body>Article one revised apples v2</body></html>");
        (await client.PostAsJsonAsync("/api/sync/url", new { url = "https://docs.public.example/post?id=1" })).EnsureSuccessStatusCode();
        var docsAfter = (await client.GetFromJsonAsync<JsonElement[]>("/api/documents"))!;
        Assert.Equal(2, docsAfter.Count(d => d.GetProperty("isActive").GetBoolean()));
    }

    [PostgresFact]
    public async Task V4Review_SyncSitemap_InvalidHtmlMalformedOrSitemapIndex_PreservesPreviousPages()
    {
        const string sitemapUrl = "https://docs.public.example/sitemap.xml";
        var routes = new ConcurrentDictionary<string, (int Status, string Body)>(StringComparer.Ordinal)
        {
            [sitemapUrl] = (200, "<urlset><url><loc>https://docs.public.example/p1</loc></url></urlset>"),
            ["https://docs.public.example/p1"] = (200, "<html><body>Published page content</body></html>")
        };
        using var factory = CreateFactoryWithFetcher(routes);
        using var client = factory.CreateClient();

        (await client.PostAsJsonAsync("/api/sync/sitemap", new { sitemapUrl })).EnsureSuccessStatusCode();
        Assert.Single((await client.GetFromJsonAsync<JsonElement[]>("/api/documents"))!);

        // 1. Maintenance HTML page (well-formed XML but not <urlset>) must NOT dismiss existing docs.
        routes[sitemapUrl] = (200, "<html><body>Temporarily unavailable</body></html>");
        var htmlRes = await client.PostAsJsonAsync("/api/sync/sitemap", new { sitemapUrl });
        Assert.Equal(HttpStatusCode.BadRequest, htmlRes.StatusCode);
        Assert.Single((await client.GetFromJsonAsync<JsonElement[]>("/api/documents"))!);

        // 2. Malformed XML must return 400 and keep prior docs.
        routes[sitemapUrl] = (200, "<urlset><url><loc>broken");
        var badXmlRes = await client.PostAsJsonAsync("/api/sync/sitemap", new { sitemapUrl });
        Assert.Equal(HttpStatusCode.BadRequest, badXmlRes.StatusCode);
        Assert.Single((await client.GetFromJsonAsync<JsonElement[]>("/api/documents"))!);

        // 3. Unsupported <sitemapindex> must return 400 and keep prior docs.
        routes[sitemapUrl] = (200, "<sitemapindex><sitemap><loc>https://docs.public.example/sub.xml</loc></sitemap></sitemapindex>");
        var indexRes = await client.PostAsJsonAsync("/api/sync/sitemap", new { sitemapUrl });
        Assert.Equal(HttpStatusCode.BadRequest, indexRes.StatusCode);
        Assert.Single((await client.GetFromJsonAsync<JsonElement[]>("/api/documents"))!);

        // 4. Legitimately empty <urlset></urlset> is valid sitemap XML and reconciles removed pages.
        routes[sitemapUrl] = (200, "<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\"></urlset>");
        var emptyRes = await client.PostAsJsonAsync("/api/sync/sitemap", new { sitemapUrl });
        emptyRes.EnsureSuccessStatusCode();
        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>("/api/documents"))!);
    }

    [PostgresFact]
    public async Task V4Review_Sync_EnforcesAccountMaxDocumentsCap_AndLeavesNoOrphanSourceOnSsrfBlock()
    {
        const string sitemapUrl = "https://docs.public.example/sitemap.xml";
        var routes = new ConcurrentDictionary<string, (int Status, string Body)>(StringComparer.Ordinal)
        {
            [sitemapUrl] = (200, "<urlset><url><loc>https://docs.public.example/p1</loc></url><url><loc>https://docs.public.example/p2</loc></url></urlset>"),
            ["https://docs.public.example/p1"] = (200, "<html><body>Page one</body></html>"),
            ["https://docs.public.example/p2"] = (200, "<html><body>Page two</body></html>"),
            ["https://docs.public.example/p3"] = (200, "<html><body>Page three</body></html>")
        };
        using var root = CreateFactoryWithFetcher(routes);
        using var factory = root.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Auth:Mode", "Enforced");
            builder.UseSetting("Auth:AdminApiKey", "test-admin-key");
        });
        using var admin = factory.CreateClient();
        (await admin.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" })).EnsureSuccessStatusCode();

        const string email = "quota-review@example.com";
        const string password = "Password123!";
        (await admin.PostAsJsonAsync("/api/admin/accounts", new
        {
            label = "Quota review", email, password, maxDocuments = 1, maxRequestsPerDay = 50, seedSampleDocs = false
        })).EnsureSuccessStatusCode();

        using var client = factory.CreateClient();
        (await client.PostAsJsonAsync("/api/auth/login", new { email, password })).EnsureSuccessStatusCode();
        var me = await client.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal(1, me.GetProperty("quota").GetProperty("maxDocuments").GetInt32());

        // SSRF blocked URL must NOT persist an orphan connector row.
        var ssrfRes = await client.PostAsJsonAsync("/api/sync/url", new { url = "http://127.0.0.1:5080/api/health" });
        Assert.Equal(HttpStatusCode.BadRequest, ssrfRes.StatusCode);
        var sourcesAfterSsrf = (await client.GetFromJsonAsync<JsonElement[]>("/api/sync/sources"))!;
        Assert.Empty(sourcesAfterSsrf);

        // Sitemap with 2 pages under MaxDocuments=1 must cap active docs at 1 and stay Partial (not completed).
        var sitemapRes = await client.PostAsJsonAsync("/api/sync/sitemap", new { sitemapUrl });
        sitemapRes.EnsureSuccessStatusCode();
        var sitemapBody = await sitemapRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Partial", sitemapBody.GetProperty("status").GetString());
        var docs = (await client.GetFromJsonAsync<JsonElement[]>("/api/documents"))!;
        Assert.Equal(1, docs.Count(d => d.GetProperty("isActive").GetBoolean()));

        // Direct single URL sync beyond MaxDocuments=1 must return 429 document_limit_exceeded.
        var extraUrlRes = await client.PostAsJsonAsync("/api/sync/url", new { url = "https://docs.public.example/p3" });
        Assert.Equal(HttpStatusCode.TooManyRequests, extraUrlRes.StatusCode);
    }

    private sealed class AdjustableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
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
