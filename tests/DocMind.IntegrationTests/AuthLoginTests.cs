using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace DocMind.IntegrationTests;

public sealed class AuthLoginTests
{
    [PostgresFact]
    public async Task AuthRateLimiter_PartitionsByClientIp_SoOneClientCannotLockOutAnother()
    {
        using var root = new EnforcedAuthWebFactory().WithWebHostBuilder(b => b.ConfigureServices(s =>
            s.AddSingleton<IStartupFilter, TestClientIpStartupFilter>()));
        using var clientA = root.CreateClient();
        clientA.DefaultRequestHeaders.Add("X-Test-Client-Ip", "198.51.100.10");
        using var clientB = root.CreateClient();
        clientB.DefaultRequestHeaders.Add("X-Test-Client-Ip", "198.51.100.20");

        for (var i = 0; i < 10; i++)
        {
            var res = await clientA.PostAsJsonAsync("/api/auth/login", new { email = "a@example.com", password = "wrong" });
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }

        var throttledA = await clientA.PostAsJsonAsync("/api/auth/login", new { email = "a@example.com", password = "wrong" });
        Assert.Equal(HttpStatusCode.TooManyRequests, throttledA.StatusCode);

        // Distinct client IP must remain unaffected by client A's exhausted quota
        var resB = await clientB.PostAsJsonAsync("/api/auth/login", new { email = "b@example.com", password = "wrong" });
        Assert.Equal(HttpStatusCode.Unauthorized, resB.StatusCode);
    }

    [PostgresFact]
    public async Task AuthRateLimiter_HonorsTrustedProxyAndCloudflareIp_ButIgnoresUntrustedSpoofedHeaders()
    {
        using var root = new EnforcedAuthWebFactory().WithWebHostBuilder(b =>
        {
            b.UseSetting("Api:TrustCloudflareHeaders", "true");
            b.UseSetting("Api:EdgeSharedSecret", "edge-secret-for-test-only-32bytes!");
            b.ConfigureServices(s => s.AddSingleton<IStartupFilter, TestClientIpStartupFilter>());
        });

        // Loopback proxy (e.g. cloudflared) forwarding distinct real edge client IPs via X-DocMind-Client-IP + X-DocMind-Edge-Secret
        using var cfClient1 = root.CreateClient();
        cfClient1.DefaultRequestHeaders.Add("X-Test-Client-Ip", "127.0.0.1");
        cfClient1.DefaultRequestHeaders.Add("X-DocMind-Edge-Secret", "edge-secret-for-test-only-32bytes!");
        cfClient1.DefaultRequestHeaders.Add("X-DocMind-Client-IP", "203.0.113.101");
        cfClient1.DefaultRequestHeaders.Add("CF-Connecting-IP", "203.0.113.101");
        cfClient1.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.101");
        cfClient1.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");

        using var cfClient2 = root.CreateClient();
        cfClient2.DefaultRequestHeaders.Add("X-Test-Client-Ip", "127.0.0.1");
        cfClient2.DefaultRequestHeaders.Add("X-DocMind-Edge-Secret", "edge-secret-for-test-only-32bytes!");
        cfClient2.DefaultRequestHeaders.Add("X-DocMind-Client-IP", "203.0.113.202");
        cfClient2.DefaultRequestHeaders.Add("CF-Connecting-IP", "203.0.113.202");
        cfClient2.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.202");

        for (var i = 0; i < 10; i++)
        {
            var res = await cfClient1.PostAsJsonAsync("/api/auth/login", new { email = "cf1@example.com", password = "wrong" });
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await cfClient1.PostAsJsonAsync("/api/auth/login", new { email = "cf1@example.com", password = "wrong" })).StatusCode);

        // Distinct client behind the same loopback tunnel must NOT be locked out
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await cfClient2.PostAsJsonAsync("/api/auth/login", new { email = "cf2@example.com", password = "wrong" })).StatusCode);

        // Direct untrusted peer spoofing rotating CF-Connecting-IP & X-Forwarded-For cannot bypass its real IP limit
        using var spoofer = root.CreateClient();
        spoofer.DefaultRequestHeaders.Add("X-Test-Client-Ip", "198.51.100.99");
        for (var i = 0; i < 10; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = JsonContent.Create(new { email = "spoof@example.com", password = "wrong" })
            };
            req.Headers.Add("CF-Connecting-IP", $"192.0.2.{i + 1}");
            req.Headers.Add("X-Forwarded-For", $"192.0.2.{i + 1}");
            Assert.Equal(HttpStatusCode.Unauthorized, (await spoofer.SendAsync(req)).StatusCode);
        }

        using var throttledSpoof = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new { email = "spoof@example.com", password = "wrong" })
        };
        throttledSpoof.Headers.Add("CF-Connecting-IP", "192.0.2.250");
        throttledSpoof.Headers.Add("X-Forwarded-For", "192.0.2.250");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await spoofer.SendAsync(throttledSpoof)).StatusCode);

        // Trusted loopback proxy without valid X-DocMind-Edge-Secret must NOT honor spoofed client IP headers
        using var missingSecretClient = root.CreateClient();
        missingSecretClient.DefaultRequestHeaders.Add("X-Test-Client-Ip", "127.0.0.1");
        missingSecretClient.DefaultRequestHeaders.Add("X-DocMind-Edge-Secret", "wrong-secret");
        for (var i = 0; i < 10; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = JsonContent.Create(new { email = "nosecret@example.com", password = "wrong" })
            };
            req.Headers.Add("X-DocMind-Client-IP", $"198.51.100.{i + 1}");
            req.Headers.Add("CF-Connecting-IP", $"198.51.100.{i + 1}");
            Assert.Equal(HttpStatusCode.Unauthorized, (await missingSecretClient.SendAsync(req)).StatusCode);
        }
        using var throttledNoSecret = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new { email = "nosecret@example.com", password = "wrong" })
        };
        throttledNoSecret.Headers.Add("X-DocMind-Client-IP", "198.51.100.250");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await missingSecretClient.SendAsync(throttledNoSecret)).StatusCode);
    }

    [PostgresFact]
    public async Task AuthMiddleware_FailsClosed_WhenAuthModeIsMisspelled()
    {
        using var root = new EnforcedAuthWebFactory().WithWebHostBuilder(b => b.UseSetting("Auth:Mode", "Enforce"));
        using var client = root.CreateClient();
        var res = await client.GetAsync("/api/notebooks");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    private sealed class TestClientIpStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (ctx, nextMiddleware) =>
            {
                if (ctx.Request.Headers.TryGetValue("X-Test-Client-Ip", out var raw)
                    && IPAddress.TryParse(raw.ToString(), out var ip))
                {
                    ctx.Connection.RemoteIpAddress = ip;
                }
                await nextMiddleware();
            });
            next(app);
        };
    }
    [PostgresFact]
    public async Task AdminAndUserLogin_CookieAuth_EnforcesRoleAndTenantIsolation()
    {
        using var root = new EnforcedAuthWebFactory();
        using var adminClient = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        using var userClient = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        var badAdminLogin = await adminClient.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "wrong-key" });
        Assert.Equal(HttpStatusCode.Unauthorized, badAdminLogin.StatusCode);

        var adminLogin = await adminClient.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" });
        Assert.Equal(HttpStatusCode.OK, adminLogin.StatusCode);

        // Cookie authenticates subsequent Admin API calls without explicit X-Admin-Key header.
        var adminSettings = await adminClient.GetAsync("/api/admin/settings");
        Assert.Equal(HttpStatusCode.OK, adminSettings.StatusCode);

        var createUser = await adminClient.PostAsJsonAsync("/api/admin/accounts", new
        {
            label = "Alice Reviewer",
            email = "Alice@Example.com",
            password = "Password123!",
            seedSampleDocs = false
        });
        Assert.Equal(HttpStatusCode.Created, createUser.StatusCode);
        var createdJson = await createUser.Content.ReadFromJsonAsync<JsonElement>();
        var userId = createdJson.GetProperty("id").GetGuid();
        Assert.Equal(10, createdJson.GetProperty("maxDocuments").GetInt32());

        var accountsList = await adminClient.GetFromJsonAsync<JsonElement[]>("/api/admin/accounts");
        Assert.NotNull(accountsList);
        var aliceSummary = Assert.Single(accountsList, a => a.GetProperty("id").GetGuid() == userId);
        Assert.Equal("alice@example.com", aliceSummary.GetProperty("email").GetString());
        Assert.True(aliceSummary.GetProperty("hasPassword").GetBoolean());
        var serializedList = JsonSerializer.Serialize(accountsList);
        Assert.DoesNotContain("Password123!", serializedList, StringComparison.Ordinal);

        // User login validates password case-insensitively on email.
        var wrongPassword = await userClient.PostAsJsonAsync("/api/auth/login", new
        {
            email = "alice@example.com",
            password = "WrongPassword!"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);

        var userLogin = await userClient.PostAsJsonAsync("/api/auth/login", new
        {
            email = "alice@example.com",
            password = "Password123!"
        });
        Assert.Equal(HttpStatusCode.OK, userLogin.StatusCode);

        var meRes = await userClient.GetFromJsonAsync<JsonElement>("/api/auth/me");
        var quota = meRes.GetProperty("quota");
        Assert.Equal("Recruiter", quota.GetProperty("role").GetString());
        Assert.Equal(0, quota.GetProperty("documentsUsed").GetInt32());
        Assert.Equal(10, quota.GetProperty("maxDocuments").GetInt32());

        // User cannot reach Admin endpoints.
        var forbidden = await userClient.GetAsync("/api/admin/settings");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        // Logout clears cookie session.
        var logout = await userClient.PostAsync("/api/auth/logout", null);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await userClient.GetAsync("/api/notebooks")).StatusCode);

        // Re-login succeeds until Admin revokes account.
        Assert.Equal(HttpStatusCode.OK, (await userClient.PostAsJsonAsync("/api/auth/login", new
        {
            email = "alice@example.com",
            password = "Password123!"
        })).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await adminClient.PostAsync($"/api/admin/accounts/{userId:D}/revoke", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await userClient.GetAsync("/api/notebooks")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await userClient.PostAsJsonAsync("/api/auth/login", new
        {
            email = "alice@example.com",
            password = "Password123!"
        })).StatusCode);
    }

    [PostgresFact]
    public async Task DemoBypassFactory_EnforcesProvisionedAccountQuota_WhenAccountCookieSignedIn()
    {
        using var root = new DocMindWebFactory();
        using var adminClient = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        using var userClient = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        var createUser = await adminClient.PostAsJsonAsync("/api/admin/accounts", new
        {
            label = "Capped User",
            email = "capped@example.com",
            password = "Password123!",
            maxDocuments = 2,
            maxRequestsPerDay = 20,
            seedSampleDocs = false
        });
        Assert.Equal(HttpStatusCode.Created, createUser.StatusCode);

        var login = await userClient.PostAsJsonAsync("/api/auth/login", new
        {
            email = "capped@example.com",
            password = "Password123!"
        });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        var me = await userClient.GetFromJsonAsync<JsonElement>("/api/auth/me");
        var quota = me.GetProperty("quota");
        Assert.False(quota.GetProperty("isBypass").GetBoolean());
        Assert.Equal(2, quota.GetProperty("maxDocuments").GetInt32());

        for (var i = 0; i < 2; i++)
        {
            using var form = new MultipartFormDataContent();
            using var content = new ByteArrayContent(Encoding.UTF8.GetBytes($"# Item {i}\n\nText {i}."));
            content.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
            form.Add(content, "file", $"item-{i}.md");
            Assert.Equal(HttpStatusCode.Accepted, (await userClient.PostAsync("/api/documents", form)).StatusCode);
        }

        using var thirdForm = new MultipartFormDataContent();
        using var thirdContent = new ByteArrayContent(Encoding.UTF8.GetBytes("# Item 2\n\nExceeds per-account limit 2."));
        thirdContent.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
        thirdForm.Add(thirdContent, "file", "item-2.md");
        var limitRes = await userClient.PostAsync("/api/documents", thirdForm);
        Assert.Equal(HttpStatusCode.TooManyRequests, limitRes.StatusCode);
        var limitBody = await limitRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("document_limit_exceeded", limitBody.GetProperty("code").GetString());
    }

    [PostgresFact]
    public async Task CookieAuth_RejectsCrossSiteCsrfRequests_AndEnforcesNoteAndNotebookLimits()
    {
        using var root = new EnforcedAuthWebFactory();
        using var adminClient = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        using var userClient = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        Assert.Equal(HttpStatusCode.OK, (await adminClient.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" })).StatusCode);

        var createUser = await adminClient.PostAsJsonAsync("/api/admin/accounts", new
        {
            label = "CSRF & Limit User",
            email = "csrf@example.com",
            password = "Password123!",
            maxNotebooks = 1,
            maxDocuments = 5,
            maxRequestsPerDay = 20,
            seedSampleDocs = false
        });
        Assert.Equal(HttpStatusCode.Created, createUser.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await userClient.PostAsJsonAsync("/api/auth/login", new
        {
            email = "csrf@example.com",
            password = "Password123!"
        })).StatusCode);

        // Cross-site state-changing request via cookie must be rejected with 403
        using var csrfReq = new HttpRequestMessage(HttpMethod.Post, "/api/notebooks")
        {
            Content = JsonContent.Create(new { title = "CSRF Notebook" })
        };
        csrfReq.Headers.Add("Sec-Fetch-Site", "cross-site");
        Assert.Equal(HttpStatusCode.Forbidden, (await userClient.SendAsync(csrfReq)).StatusCode);

        // Same-origin notebook creation respects maxNotebooks = 1
        var nb1 = await userClient.PostAsJsonAsync("/api/notebooks", new { title = "Allowed Notebook" });
        Assert.Equal(HttpStatusCode.Created, nb1.StatusCode);
        var nbId = (await nb1.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var nb2 = await userClient.PostAsJsonAsync("/api/notebooks", new { title = "Second Notebook" });
        Assert.Equal(HttpStatusCode.TooManyRequests, nb2.StatusCode);

        // Oversized note (> 200 KiB) must be rejected with 400
        var hugeNote = new string('x', 205 * 1024);
        var noteRes = await userClient.PostAsJsonAsync($"/api/notebooks/{nbId}/notes", new { title = "Huge", content = hugeNote });
        Assert.Equal(HttpStatusCode.BadRequest, noteRes.StatusCode);
    }
}
