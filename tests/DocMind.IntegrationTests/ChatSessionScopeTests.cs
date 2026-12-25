using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.Extensions.AI;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DocMind.IntegrationTests;

public sealed class ChatSessionScopeTests
{
    [Fact]
    public async Task DirectCallOnlyLooksUpSessionBeforeRejectingMismatch()
    {
        var store = DispatchProxy.Create<IDocumentStore, SessionLookup>();
        var session = new ChatSession { Title = "Original", NotebookId = Guid.NewGuid() };
        ((SessionLookup)store).Session = session;
        var chat = new RagChatService(DispatchProxy.Create<IEmbeddingGenerator<string, Embedding<float>>, SessionLookup>(),
            DispatchProxy.Create<IChatClient, SessionLookup>(), store, new NoOpReranker(),
            DispatchProxy.Create<ITenantContext, SessionLookup>(), PromptBaselineTests.Session(),
            DispatchProxy.Create<IDocumentTreeStore, SessionLookup>(), DispatchProxy.Create<IQueryRewriter, SessionLookup>(),
            DispatchProxy.Create<IStructuredTableQueryService, SessionLookup>());
        var events = new List<ChatStreamEvent>();
        var request = new ChatRequest("Mismatch", SessionId: session.Id, NotebookId: Guid.NewGuid());
        await foreach (var item in chat.StreamAnswerAsync(request, "Mock")) events.Add(item);
        Assert.Equal("error", Assert.Single(events).Type);
    }

    public class SessionLookup : DispatchProxy
    {
        public ChatSession? Session { get; set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(IDocumentStore.GetChatSessionAsync) && Session?.Id == (Guid?)args![0])
                return Task.FromResult(Session);
            throw new InvalidOperationException($"Unexpected call before rejection: {method?.Name}");
        }
    }

    [Fact]
    public async Task SameTenantMismatchDoesNotWriteOrConsumeQuota()
    {
        using var factory = new EnforcedAuthWebFactory();
        await CheckScopeAsync(factory);
    }

    [PostgresFact]
    public async Task PostgresEnforcesTheSameSessionBoundary()
    {
        var name = $"session_{Guid.NewGuid():N}";
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("DOCMIND_TEST_POSTGRES"))
            { Pooling = false };
        await using var admin = new NpgsqlConnection(settings.ConnectionString);
        await admin.OpenAsync();
        await new NpgsqlCommand($"CREATE DATABASE {name}", admin).ExecuteNonQueryAsync();
        try
        {
            settings.Database = name;
            using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureServices(TestPdfEngine.Configure);
                TestPostgresDatabase.ConfigureEnforcedDefaults(builder);
                builder.UseSetting("Persistence:AutoMigrateOnStartup", "true")
                    .UseSetting("ConnectionStrings:DefaultConnection", settings.ConnectionString);
            });
            await CheckScopeAsync(factory);
        }
        finally
        {
            await new NpgsqlCommand($"DROP DATABASE {name} WITH (FORCE)", admin).ExecuteNonQueryAsync();
        }
    }

    private static async Task CheckScopeAsync(WebApplicationFactory<Program> factory)
    {
        using var admin = factory.CreateClient();
        admin.DefaultRequestHeaders.Add("X-Admin-Key", "test-admin-key");
        using var api = factory.CreateClient();
        var created = await admin.PostAsJsonAsync("/api/admin/accounts",
            new CreateAccountRequest("Session fixture", MaxRequestsPerDay: 3, SeedSampleDocs: false));
        var account = await created.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        var invite = account.GetProperty("inviteToken").GetString()!;
        (await api.PostAsJsonAsync("/api/auth/redeem", new RedeemInviteRequest(invite))).EnsureSuccessStatusCode();

        async Task<Guid> Notebook(string title)
        {
            var result = await api.PostAsJsonAsync("/api/notebooks", new CreateNotebookRequest(title));
            return (await result.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }
        var a = await Notebook("A");
        var b = await Notebook("B");
        var first = await api.PostAsJsonAsync("/api/chat/stream", new ChatRequest("First", NotebookId: a));
        Assert.Contains("\"type\":\"done\"", await first.EnsureSuccessStatusCode().Content.ReadAsStringAsync());
        var sessions = await api.GetFromJsonAsync<JsonElement[]>($"/api/notebooks/{a}/sessions");
        var id = Assert.Single(sessions!).GetProperty("id").GetGuid();
        var before = await api.GetStringAsync($"/api/sessions/{id}/messages");
        var mismatch = await api.PostAsJsonAsync("/api/chat/stream", new ChatRequest("Wrong", NotebookId: b,
            SessionId: id, SelectedNodeIds: [Guid.NewGuid()]));
        Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
        Assert.Equal("application/json", mismatch.Content.Headers.ContentType?.MediaType);
        var body = await mismatch.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("session_notebook_mismatch", body.GetProperty("code").GetString());
        Assert.DoesNotContain(id.ToString(), body.GetRawText());
        Assert.Equal(before, await api.GetStringAsync($"/api/sessions/{id}/messages"));
        Assert.Empty((await api.GetFromJsonAsync<JsonElement[]>($"/api/notebooks/{b}/sessions"))!);
        var quota = await api.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal(1, quota.GetProperty("quota").GetProperty("requestsUsedToday").GetInt32());

        foreach (var notebook in new Guid?[] { a, null })
        {
            var valid = await api.PostAsJsonAsync("/api/chat/stream", new ChatRequest("More", NotebookId: notebook, SessionId: id));
            var stream = await valid.EnsureSuccessStatusCode().Content.ReadAsStringAsync();
            Assert.Contains(id.ToString(), stream);
            Assert.Contains("\"type\":\"done\"", stream);
        }
        Assert.Equal(6, (await api.GetFromJsonAsync<JsonElement[]>($"/api/sessions/{id}/messages"))!.Length);

        var foreign = await admin.PostAsJsonAsync("/api/chat/stream", new ChatRequest("Private", SessionId: id));
        var missing = await admin.PostAsJsonAsync("/api/chat/stream", new ChatRequest("Private", SessionId: Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(foreign.StatusCode, missing.StatusCode);
        Assert.Equal(await foreign.Content.ReadAsStringAsync(), await missing.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ExistingSessionWithoutNotebookCannotRetrieveOtherNotebook()
    {
        using var factory = new DocMindWebFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<IDocumentStore>();
        var notebook = await store.EnsureDefaultNotebookAsync();
        var other = new Notebook { Title = "Other" };
        await store.SaveNotebookAsync(other);
        using var data = new MemoryStream(Encoding.UTF8.GetBytes("The fixture cutoff is midnight."));
        var doc = (await services.GetRequiredService<DocumentIngestionService>()
            .IngestAsync(data, "other.txt", "text/plain", data.Length, other.Id)).Document;
        var session = new ChatSession { Title = "Original", NotebookId = notebook.Id };
        await store.SaveChatSessionAsync(session);
        using var api = factory.CreateClient();
        var result = await api.PostAsJsonAsync("/api/chat/stream",
            new ChatRequest("Fixture cutoff?", SessionId: session.Id, DocumentIds: [doc.Id]));
        var stream = await result.EnsureSuccessStatusCode().Content.ReadAsStringAsync();
        Assert.Contains("\"type\":\"done\"", stream);
        Assert.DoesNotContain("other.txt", stream);
        Assert.DoesNotContain("midnight", stream);
    }

    [Fact]
    public async Task MissingSessionDoesNotCreateReplacement()
    {
        using var factory = new DocMindWebFactory();
        using var api = factory.CreateClient();
        var missing = await api.PostAsJsonAsync("/api/chat/stream", new ChatRequest("Question", SessionId: Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("session_unavailable", (await missing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }
}
