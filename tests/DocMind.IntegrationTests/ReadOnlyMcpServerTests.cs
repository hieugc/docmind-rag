using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DocMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DocMind.IntegrationTests;

public sealed class ReadOnlyMcpServerTests
{
    [PostgresFact]
    public async Task McpEndpoint_RequiresAuth_RejectsRevokedTokens_AndRejectsClientSuppliedTenantId()
    {
        using var root = new EnforcedAuthWebFactory();
        using var anon = root.CreateClient();
        using var admin = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        using var user = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        // 1. Unauthenticated MCP call rejected with 401.
        var anonRes = await anon.PostAsJsonAsync("/api/mcp", new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/list"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, anonRes.StatusCode);

        // Provision user and login.
        Assert.Equal(HttpStatusCode.OK,
            (await admin.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" })).StatusCode);
        var created = await admin.PostAsJsonAsync("/api/admin/accounts", new
        {
            label = "MCP Auth Tester",
            email = "mcp-auth@example.com",
            password = "Password123!",
            maxRequestsPerDay = 10,
            seedSampleDocs = false
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdJson = await created.Content.ReadFromJsonAsync<JsonElement>();
        var accountId = createdJson.GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.OK,
            (await user.PostAsJsonAsync("/api/auth/login", new { email = "mcp-auth@example.com", password = "Password123!" })).StatusCode);

        // 2. Client-supplied tenantId argument must be rejected cleanly with JSON-RPC -32602.
        var spoofRes = await user.PostAsJsonAsync("/api/mcp", new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "tools/call",
            @params = new
            {
                name = "list_notebooks",
                arguments = new { tenantId = Guid.NewGuid() }
            }
        });
        Assert.Equal(HttpStatusCode.OK, spoofRes.StatusCode);
        var spoofJson = await spoofRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(-32602, spoofJson.GetProperty("error").GetProperty("code").GetInt32());

        // 3. Revoked account token must immediately receive 401.
        var revokeRes = await admin.PatchAsJsonAsync($"/api/admin/accounts/{accountId}", new { isRevoked = true });
        Assert.Equal(HttpStatusCode.OK, revokeRes.StatusCode);

        var revokedCall = await user.PostAsJsonAsync("/api/mcp", new
        {
            jsonrpc = "2.0",
            id = 3,
            method = "tools/list"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, revokedCall.StatusCode);
    }

    [PostgresFact]
    public async Task McpN51_LookupTools_NeverCreateDefaultNotebook_EnforceTenantIsolation_AndReverifyCitations()
    {
        using var root = new EnforcedAuthWebFactory();
        using var admin = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        using var tenantA = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        using var tenantB = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        Assert.Equal(HttpStatusCode.OK,
            (await admin.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" })).StatusCode);

        var acctA = await CreateAndLoginAsync(admin, tenantA, "mcp-tenant-a@example.com", maxRequestsPerDay: 20);
        var acctB = await CreateAndLoginAsync(admin, tenantB, "mcp-tenant-b@example.com", maxRequestsPerDay: 20);

        // 1. Fresh tenant calling list_notebooks via MCP must receive [] and create 0 notebooks in DB.
        var nbRes = await CallMcpToolAsync(tenantA, "list_notebooks", new { });
        Assert.Empty(nbRes.GetProperty("notebooks").EnumerateArray());
        using (var checkScope = root.Services.CreateScope())
        {
            var db = checkScope.ServiceProvider.GetRequiredService<DocMindDbContext>();
            var nbCount = await db.Notebooks.IgnoreQueryFilters().CountAsync(n => n.TenantId == acctA.TenantId);
            Assert.Equal(0, nbCount);
        }

        // 2. Upload document into Tenant A via REST, then compare MCP vs REST lookup and search.
        var docId = await UploadMarkdownAsync(tenantA, "mcp_quote_a.md",
            "# Bao gia MCP Alpha\nSKU: MCP-SKU-900\nDon gia: 35.000.000 VND\nThue VAT: 8%");

        var restDocs = await tenantA.GetFromJsonAsync<JsonElement[]>("/api/documents");
        var mcpDocs = await CallMcpToolAsync(tenantA, "list_documents", new { });
        var restIds = restDocs!.Select(d => d.GetProperty("id").GetGuid()).OrderBy(x => x).ToArray();
        var mcpIds = mcpDocs.GetProperty("documents").EnumerateArray()
            .Select(d => d.GetProperty("id").GetGuid()).OrderBy(x => x).ToArray();
        Assert.Equal(restIds, mcpIds);

        var searchResult = await CallMcpToolAsync(tenantA, "search_documents", new { query = "MCP-SKU-900", topK = 3 });
        var hit = Assert.Single(searchResult.GetProperty("results").EnumerateArray());
        Assert.Equal(docId, hit.GetProperty("documentId").GetGuid());
        var chunkId = hit.GetProperty("chunkId").GetGuid();

        // 3. get_citation works for Tenant A, denied for Tenant B (cross-tenant).
        var citationA = await CallMcpToolAsync(tenantA, "get_citation", new { chunkId });
        Assert.True(citationA.GetProperty("found").GetBoolean());
        Assert.Contains("MCP-SKU-900", citationA.GetProperty("citation").GetProperty("content").GetString() ?? "");

        var citationB = await CallMcpToolAsync(tenantB, "get_citation", new { chunkId });
        Assert.False(citationB.GetProperty("found").GetBoolean());

        // 4. After Tenant A removes the document, re-reading the same chunkId must immediately fail.
        var deleteRes = await tenantA.DeleteAsync($"/api/documents/{docId}");
        Assert.Equal(HttpStatusCode.NoContent, deleteRes.StatusCode);

        var citationAfterDelete = await CallMcpToolAsync(tenantA, "get_citation", new { chunkId });
        Assert.False(citationAfterDelete.GetProperty("found").GetBoolean());
        Assert.NotEqual(acctA.TenantId, acctB.TenantId);
    }

    [PostgresFact]
    public async Task McpN52_AskDocumentsAndQueryTables_AreStateless_AndChargeQuotaExactlyOnce()
    {
        using var root = new EnforcedAuthWebFactory();
        using var admin = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        using var user = root.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        Assert.Equal(HttpStatusCode.OK,
            (await admin.PostAsJsonAsync("/api/auth/admin/login", new { adminKey = "test-admin-key" })).StatusCode);
        var acct = await CreateAndLoginAsync(admin, user, "mcp-stateless@example.com", maxRequestsPerDay: 3);

        var docId = await UploadMarkdownAsync(user, "mcp_stateless_doc.md",
            "# Stateless MCP Test\nSKU: STATELESS-42\nPrice: 12,000,000 VND\nVAT: 10%");

        var (nbBefore, docBefore, sessBefore, msgBefore) = await CountTenantRowsAsync(root, acct.TenantId);
        var usedBefore = (await user.GetFromJsonAsync<JsonElement>("/api/auth/me"))
            .GetProperty("quota").GetProperty("requestsUsedToday").GetInt32();

        // Call 1: ask_documents (quota usedBefore -> usedBefore + 1)
        var askRes = await CallMcpToolAsync(user, "ask_documents", new { query = "What is the price of STATELESS-42?", documentIds = new[] { docId } });
        Assert.False(string.IsNullOrWhiteSpace(askRes.GetProperty("answer").GetString()));
        Assert.NotEmpty(askRes.GetProperty("citations").EnumerateArray());

        // Call 2: query_tables (quota usedBefore + 1 -> usedBefore + 2 == 3)
        var tableRes = await CallMcpToolAsync(user, "query_tables", new { query = "SUM(Price)", documentIds = new[] { docId } });
        Assert.True(tableRes.TryGetProperty("matched", out _));

        // Zero DB mutations: no notebooks, documents, sessions, or messages created or altered.
        var (nbAfter, docAfter, sessAfter, msgAfter) = await CountTenantRowsAsync(root, acct.TenantId);
        Assert.Equal((nbBefore, docBefore, sessBefore, msgBefore), (nbAfter, docAfter, sessAfter, msgAfter));
        Assert.Equal(0, sessAfter);
        Assert.Equal(0, msgAfter);

        // Verify exact quota charge (+2 total for the 2 MCP calls) and that next call is rejected without double-charging.
        var me = await user.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal(usedBefore + 2, me.GetProperty("quota").GetProperty("requestsUsedToday").GetInt32());

        var thirdRes = await user.PostAsJsonAsync("/api/mcp", new
        {
            jsonrpc = "2.0",
            id = 99,
            method = "tools/call",
            @params = new { name = "ask_documents", arguments = new { query = "Another question" } }
        });
        Assert.Equal(HttpStatusCode.OK, thirdRes.StatusCode);
        var thirdJson = await thirdRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(thirdJson.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Contains("quota_exceeded", thirdJson.GetProperty("result").GetRawText(), StringComparison.OrdinalIgnoreCase);

        var meAfterReject = await user.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal(usedBefore + 2, meAfterReject.GetProperty("quota").GetProperty("requestsUsedToday").GetInt32());
    }

    [PostgresFact]
    public async Task V4Review_McpHandshake_AcceptsInitializedNotificationWith202EmptyBody()
    {
        using var app = new DocMindWebFactory();
        using var client = app.CreateClient();

        var initRes = await client.PostAsJsonAsync("/api/mcp", new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "initialize",
            @params = new { protocolVersion = "2025-03-26", capabilities = new { }, clientInfo = new { name = "review", version = "1.0" } }
        });
        initRes.EnsureSuccessStatusCode();

        var notifRes = await client.PostAsJsonAsync("/api/mcp", new
        {
            jsonrpc = "2.0",
            method = "notifications/initialized"
        });
        var notifBody = await notifRes.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Accepted, notifRes.StatusCode);
        Assert.Equal(0, notifBody.Length);

        var toolsRes = await client.PostAsJsonAsync("/api/mcp", new
        {
            jsonrpc = "2.0",
            id = 2,
            method = "tools/list"
        });
        toolsRes.EnsureSuccessStatusCode();
        var toolsJson = await toolsRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.NotEmpty(toolsJson.GetProperty("result").GetProperty("tools").EnumerateArray());
    }

    private static async Task<(Guid AccountId, Guid TenantId)> CreateAndLoginAsync(
        HttpClient admin, HttpClient user, string email, int maxRequestsPerDay)
    {
        var created = await admin.PostAsJsonAsync("/api/admin/accounts", new
        {
            label = email,
            email,
            password = "Password123!",
            maxRequestsPerDay,
            seedSampleDocs = false
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var json = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.OK,
            (await user.PostAsJsonAsync("/api/auth/login", new { email, password = "Password123!" })).StatusCode);
        return (json.GetProperty("id").GetGuid(), json.GetProperty("tenantId").GetGuid());
    }

    private static async Task<JsonElement> CallMcpToolAsync(HttpClient client, string name, object arguments)
    {
        var res = await client.PostAsJsonAsync("/api/mcp", new
        {
            jsonrpc = "2.0",
            id = Guid.NewGuid().ToString("N"),
            method = "tools/call",
            @params = new { name, arguments }
        });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var envelope = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(envelope.TryGetProperty("error", out var err) && err.ValueKind != JsonValueKind.Null,
            $"Unexpected JSON-RPC error: {envelope}");
        var result = envelope.GetProperty("result");
        Assert.False(result.TryGetProperty("isError", out var isErr) && isErr.GetBoolean(),
            $"Unexpected MCP tool error: {result}");
        return result.GetProperty("structuredContent").Clone();
    }

    private static async Task<(int Notebooks, int Docs, int Sessions, int Messages)> CountTenantRowsAsync(
        EnforcedAuthWebFactory root, Guid tenantId)
    {
        using var scope = root.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DocMindDbContext>();
        return (
            await db.Notebooks.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId),
            await db.Documents.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId),
            await db.ChatSessions.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId),
            await db.ChatMessages.IgnoreQueryFilters().CountAsync(x => x.TenantId == tenantId)
        );
    }

    private static async Task<Guid> UploadMarkdownAsync(HttpClient client, string fileName, string markdown)
    {
        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(markdown));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/markdown");
        form.Add(content, "file", fileName);
        var uploadRes = await client.PostAsync("/api/documents", form);
        Assert.Equal(HttpStatusCode.Accepted, uploadRes.StatusCode);
        var json = await uploadRes.Content.ReadFromJsonAsync<JsonElement>();
        var docId = json.GetProperty("id").GetGuid();
        var jobId = json.GetProperty("jobId").GetGuid();
        for (var i = 0; i < 60; i++)
        {
            var job = await client.GetFromJsonAsync<JsonElement>($"/api/jobs/{jobId}");
            var status = job.GetProperty("status").GetString();
            if (status == "Ready") return docId;
            if (status == "Failed") throw new InvalidOperationException($"Upload failed: {job}");
            await Task.Delay(50);
        }
        throw new TimeoutException($"Upload job {jobId} did not finish.");
    }
}
