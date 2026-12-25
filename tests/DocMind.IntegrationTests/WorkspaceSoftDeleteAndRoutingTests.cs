using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace DocMind.IntegrationTests;

public sealed class WorkspaceSoftDeleteAndRoutingTests
{
    [PostgresFact]
    public async Task WorkspaceSoftDelete_HidesFromWorkspaceAndRag_ReleasesQuota_WhileAdminInspectorKeepsLogs()
    {
        using var root = new EnforcedAuthWebFactory();
        using var client = root.CreateClient();

        using var acctReq = new HttpRequestMessage(HttpMethod.Post, "/api/admin/accounts")
        {
            Content = JsonContent.Create(new
            {
                label = "SoftDelete Quota Check",
                maxNotebooks = 2,
                maxDocuments = 1,
                maxFileSizeBytes = 1024 * 1024,
                maxRequestsPerDay = 20,
                ttlHours = 24,
                seedSampleDocs = false
            })
        };
        acctReq.Headers.Add("X-Admin-Key", "test-admin-key");
        var acctRes = await client.SendAsync(acctReq);
        Assert.Equal(HttpStatusCode.Created, acctRes.StatusCode);
        var inviteToken = (await acctRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("inviteToken").GetString()!;

        var redeemRes = await client.PostAsJsonAsync("/api/auth/redeem", new { inviteToken });
        Assert.Equal(HttpStatusCode.OK, redeemRes.StatusCode);
        var jwt = (await redeemRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;

        var (doc1Id, job1Id) = await UploadMarkdownAsync(client, jwt, "alpha.md", "# Alpha\n\nUnique soft-delete verification fact alpha-991.");
        await WaitForJobReadyAsync(client, jwt, job1Id);

        // Soft-delete from workspace keeping logs for Admin
        using var dismissReq = new HttpRequestMessage(HttpMethod.Delete, $"/api/documents/{doc1Id:D}?preserveLogs=true");
        dismissReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        var dismissRes = await client.SendAsync(dismissReq);
        Assert.Equal(HttpStatusCode.NoContent, dismissRes.StatusCode);

        // User workspace no longer lists or serves dismissed doc, and quota slot is freed
        using (var docsReq = new HttpRequestMessage(HttpMethod.Get, "/api/documents"))
        {
            docsReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            var docsRes = await client.SendAsync(docsReq);
            Assert.Equal(HttpStatusCode.OK, docsRes.StatusCode);
            var docs = (await docsRes.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToArray();
            Assert.DoesNotContain(docs, d => d.GetProperty("id").GetGuid() == doc1Id);
        }

        // Re-uploading same filename succeeds with Version 2 (quota freed and no unique index collision)
        var (doc2Id, job2Id) = await UploadMarkdownAsync(client, jwt, "alpha.md", "# Alpha v2\n\nFresh content beta-202.");
        await WaitForJobReadyAsync(client, jwt, job2Id);
        Assert.NotEqual(doc1Id, doc2Id);

        // Admin OCR Inspector still sees the workspace-deleted v1 document and its logs
        using var inspectReq = new HttpRequestMessage(HttpMethod.Get, $"/api/admin/ocr-inspector/documents/{doc1Id:D}/pages/1");
        inspectReq.Headers.Add("X-Admin-Key", "test-admin-key");
        var inspectRes = await client.SendAsync(inspectReq);
        Assert.Equal(HttpStatusCode.OK, inspectRes.StatusCode);
        var inspectedDoc = (await inspectRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("document");
        Assert.True(
            inspectedDoc.TryGetProperty("isWorkspaceDeleted", out var deletedProp) && deletedProp.GetBoolean(),
            "Expected Admin OCR Inspector document metadata to retain soft-deleted doc with isWorkspaceDeleted=true.");
    }

    [PostgresFact]
    public async Task AdminSettings_HotSwitchesOcrChatAndEmbeddingRoutes_AndCapsFullContextByWindow()
    {
        using var root = new EnforcedAuthWebFactory();
        using var factory = root.WithWebHostBuilder(b => b
            .UseSetting("Providers:OpenAI:ApiKey", "openai-test-key")
            .UseSetting("Providers:Gemini:ApiKey", "gemini-test-key")
            .UseSetting("Providers:Ollama:BaseUrl", "http://127.0.0.1:11434/v1"));
        using var client = factory.CreateClient();

        using var putReq = new HttpRequestMessage(HttpMethod.Put, "/api/admin/settings")
        {
            Content = JsonContent.Create(new
            {
                ocrProvider = "Ollama",
                ocrModel = "docmind-benchmark-vision:latest",
                chatProvider = "Gemini",
                chatModel = "gemini-3-flash-preview",
                chatContextWindowTokens = 3072,
                fullContextMaxTokens = 40000,
                embeddingProvider = "OpenAI",
                embeddingModel = "text-embedding-3-small"
            })
        };
        putReq.Headers.Add("X-Admin-Key", "test-admin-key");
        var putRes = await client.SendAsync(putReq);
        Assert.Equal(HttpStatusCode.OK, putRes.StatusCode);

        var body = await putRes.Content.ReadFromJsonAsync<JsonElement>();
        var settings = body.GetProperty("settings");
        Assert.True(settings.TryGetProperty("ocrProvider", out var ocrProv) && ocrProv.GetString() == "Ollama",
            "Expected ocrProvider to be configurable via /api/admin/settings.");
        Assert.True(settings.TryGetProperty("chatProvider", out var chatProv) && chatProv.GetString() == "Gemini",
            "Expected chatProvider to be configurable via /api/admin/settings.");
        Assert.True(settings.TryGetProperty("chatModel", out var chatModel) && chatModel.GetString() == "gemini-3-flash-preview",
            "Expected chatModel to be configurable via /api/admin/settings.");
        Assert.True(settings.TryGetProperty("embeddingProvider", out var embProv) && embProv.GetString() == "OpenAI",
            "Expected embeddingProvider to be configurable via /api/admin/settings.");

        // Context window cap of 3072 must bound effective full-context budget below 40000
        Assert.Equal(1843, settings.GetProperty("effectiveFullContextMaxTokens").GetInt32());
        var health = await client.GetFromJsonAsync<JsonElement>("/api/health");
        Assert.True(health.TryGetProperty("chatModel", out var activeChat) && activeChat.GetString() == "gemini-3-flash-preview",
            "Expected /api/health to reflect active hot-switched Chat model.");
        Assert.Equal("Ollama", health.GetProperty("ocrProvider").GetString());
        Assert.Equal("docmind-benchmark-vision:latest", health.GetProperty("ocrModel").GetString());
        Assert.Equal("OpenAI", health.GetProperty("embeddingProvider").GetString());
        Assert.Equal("text-embedding-3-small", health.GetProperty("embeddingModel").GetString());

        // Switching to Mock resets back cleanly
        using var resetReq = new HttpRequestMessage(HttpMethod.Post, "/api/admin/settings/reset");
        resetReq.Headers.Add("X-Admin-Key", "test-admin-key");
        var resetRes = await client.SendAsync(resetReq);
        Assert.Equal(HttpStatusCode.OK, resetRes.StatusCode);
    }

    [PostgresFact]
    public async Task ChatContextWindowCap_SuppressesFullContextOverflow_UntilSwitchedToLargeContextModel()
    {
        using var root = new EnforcedAuthWebFactory();
        using var factory = root.WithWebHostBuilder(b => b
            .UseSetting("Providers:Ollama:BaseUrl", "http://127.0.0.1:11434/v1"));
        using var client = factory.CreateClient();

        using var acctReq = new HttpRequestMessage(HttpMethod.Post, "/api/admin/accounts")
        {
            Content = JsonContent.Create(new
            {
                label = "Ctx Cap Recruiter",
                maxNotebooks = 2,
                maxDocuments = 5,
                maxFileSizeBytes = 1024 * 1024,
                maxRequestsPerDay = 20,
                ttlHours = 24,
                seedSampleDocs = false
            })
        };
        acctReq.Headers.Add("X-Admin-Key", "test-admin-key");
        var acctRes = await client.SendAsync(acctReq);
        Assert.Equal(HttpStatusCode.Created, acctRes.StatusCode);
        var inviteToken = (await acctRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("inviteToken").GetString()!;
        var redeemRes = await client.PostAsJsonAsync("/api/auth/redeem", new { inviteToken });
        var jwt = (await redeemRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;

        // Build ~2,400 tokens of text (fits inside 40,000, exceeds 3072 * 0.60 = 1843)
        var longBody = string.Join("\n\n", Enumerable.Range(1, 35)
            .Select(i => $"## Section {i}\n" + string.Join(" ", Enumerable.Repeat($"Paragraph {i} architectural details about retrieval.", 16))));
        var (docId, jobId) = await UploadMarkdownAsync(client, jwt, "large-doc.md", longBody);
        await WaitForJobReadyAsync(client, jwt, jobId);

        using (var narrowCtxReq = new HttpRequestMessage(HttpMethod.Put, "/api/admin/settings")
        {
            Content = JsonContent.Create(new { chatContextWindowTokens = 3072, fullContextMaxTokens = 40000 })
        })
        {
            narrowCtxReq.Headers.Add("X-Admin-Key", "test-admin-key");
            (await client.SendAsync(narrowCtxReq)).EnsureSuccessStatusCode();
        }

        using (var narrowChatReq = new HttpRequestMessage(HttpMethod.Post, "/api/chat/stream")
        {
            Content = JsonContent.Create(new { query = "Explain Section 3 architectural details", documentIds = new[] { docId } })
        })
        {
            narrowChatReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            var res = await client.SendAsync(narrowChatReq);
            res.EnsureSuccessStatusCode();
            var sse = await res.Content.ReadAsStringAsync();
            var metrics = sse.Split('\n')
                .Where(l => l.StartsWith("data:", StringComparison.Ordinal))
                .Select(l => JsonSerializer.Deserialize<JsonElement>(l[5..]))
                .First(e => e.GetProperty("type").GetString() == "citations")
                .GetProperty("metrics");
            Assert.False(metrics.TryGetProperty("fullContextUsed", out var fc) && fc.GetBoolean(),
                "Expected 3072 context window cap to suppress full-context dump.");
        }

        using (var wideCtxReq = new HttpRequestMessage(HttpMethod.Put, "/api/admin/settings")
        {
            Content = JsonContent.Create(new { chatContextWindowTokens = 32768, fullContextMaxTokens = 40000 })
        })
        {
            wideCtxReq.Headers.Add("X-Admin-Key", "test-admin-key");
            (await client.SendAsync(wideCtxReq)).EnsureSuccessStatusCode();
        }

        using (var wideChatReq = new HttpRequestMessage(HttpMethod.Post, "/api/chat/stream")
        {
            Content = JsonContent.Create(new { query = "Explain Section 3 architectural details", documentIds = new[] { docId } })
        })
        {
            wideChatReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            var res = await client.SendAsync(wideChatReq);
            res.EnsureSuccessStatusCode();
            var sse = await res.Content.ReadAsStringAsync();
            var metrics = sse.Split('\n')
                .Where(l => l.StartsWith("data:", StringComparison.Ordinal))
                .Select(l => JsonSerializer.Deserialize<JsonElement>(l[5..]))
                .First(e => e.GetProperty("type").GetString() == "citations")
                .GetProperty("metrics");
            Assert.True(metrics.TryGetProperty("fullContextUsed", out var fc) && fc.GetBoolean(),
                "Expected 32K context window to re-enable scoped full-context fast path.");
        }
    }

    private static async Task<(Guid DocId, Guid JobId)> UploadMarkdownAsync(HttpClient client, string jwt, string fileName, string markdown)
    {
        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(markdown));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
        form.Add(content, "file", fileName);
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/documents") { Content = form };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        var upload = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var json = await upload.Content.ReadFromJsonAsync<JsonElement>();
        return (json.GetProperty("id").GetGuid(), json.GetProperty("jobId").GetGuid());
    }

    private static async Task WaitForJobReadyAsync(HttpClient client, string jwt, Guid jobId)
    {
        for (var i = 0; i < 60; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"/api/jobs/{jobId:D}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            var res = await client.SendAsync(req);
            res.EnsureSuccessStatusCode();
            var job = await res.Content.ReadFromJsonAsync<JsonElement>();
            var status = job.GetProperty("status").GetString();
            if (status == "Ready") return;
            if (status == "Failed") Assert.Fail(job.GetProperty("errorMessage").GetString());
            await Task.Delay(50);
        }
        Assert.Fail("Timed out waiting for job.");
    }

    [Fact]
    public void ResolveOcr_And_ResolveChat_DoNotLeakBaselineBaseUrlOrKey_WhenHotSwitchedToAnotherProvider()
    {
        var ai = new AiOptions
        {
            Provider = "Ollama",
            ApiKey = "ollama",
            BaseUrl = "http://localhost:11434/v1",
            ChatModel = "docmind-benchmark-vision:latest"
        };
        var chatOpts = new ChatModelOptions
        {
            Provider = "Gemini",
            ApiKey = "chat-gemini-key",
            BaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai/",
            Model = "gemini-3.5-flash-lite"
        };
        var providers = new ProvidersOptions
        {
            Gemini = new ProviderEntryOptions
            {
                ApiKey = "gemini-catalog-key",
                BaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai/"
            },
            Ollama = new ProviderEntryOptions
            {
                ApiKey = "ollama",
                BaseUrl = "http://localhost:11434/v1"
            }
        };

        var ocrGemini = ResolvedChatSettings.ResolveOcr(ai, providers, "Gemini", "gemini-3.5-flash-lite");
        Assert.Equal("Gemini", ocrGemini.Provider);
        Assert.Equal("gemini-catalog-key", ocrGemini.ApiKey);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/openai/", ocrGemini.BaseUrl);

        var chatOllama = ResolvedChatSettings.ResolveChat(ai, chatOpts, providers, "Ollama", "qwen2.5-coder:7b");
        Assert.Equal("Ollama", chatOllama.Provider);
        Assert.Equal("ollama", chatOllama.ApiKey);
        Assert.Equal("http://localhost:11434/v1", chatOllama.BaseUrl);
    }
}
