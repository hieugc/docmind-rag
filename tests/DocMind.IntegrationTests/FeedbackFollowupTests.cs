using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace DocMind.IntegrationTests;

public sealed class FeedbackFollowupTests
{
    private static async Task<(Guid Session, Guid Answer)> SeedThread(IDocumentStore store, Guid notebookId)
    {
        var session = new ChatSession { NotebookId = notebookId, Title = "test" };
        await store.SaveChatSessionAsync(session);
        var question = new StoredChatMessage { SessionId = session.Id, Role = "user", Content = "delivery terms" };
        await store.SaveChatMessageAsync(question);
        var answer = new StoredChatMessage { SessionId = session.Id, Role = "assistant", Content = "answer", InReplyToId = question.Id };
        await store.SaveChatMessageAsync(answer);
        return (session.Id, answer.Id);
    }

    private static async Task<Guid> Vote(HttpClient client, Guid answer, string vote)
    {
        using var response = await client.PutAsJsonAsync($"/api/chat/messages/{answer}/feedback", new { vote, comment = "checked" });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    [PostgresFact]
    public Task InactiveReviewedSourceIsRejected() => ReviewedSource("archived.pdf", HttpStatusCode.BadRequest);

    [PostgresFact]
    public Task ActiveReviewedSourceAcceptsPaddedFileName() => ReviewedSource("  report.pdf  ", HttpStatusCode.OK);

    private static async Task ReviewedSource(string fileName, HttpStatusCode expected)
    {
        using var app = new DocMindWebFactory();
        using var client = app.CreateClient();
        using var scope = app.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var book = await store.EnsureDefaultNotebookAsync();
        foreach (var (name, active) in new[] { ("archived.pdf", false), ("report.pdf", true) })
        {
            var doc = new KnowledgeDocument { FileName = name, ContentHash = name, ContentType = "application/pdf",
                TenantId = book.TenantId, NotebookId = book.Id, Status = DocumentStatus.Indexed, IsActive = active };
            doc.Chunks.Add(new DocumentChunk { DocumentId = doc.Id, Content = "delivery terms" });
            await store.SaveAsync(doc);
        }
        var thread = await SeedThread(store, book.Id);
        var id = await Vote(client, thread.Answer, "up");
        using var response = await client.PostAsJsonAsync("/api/eval/feedback/run", new[]
        {
            new { feedbackId = id, expectedSourceFile = fileName }
        });
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            var result = Assert.Single((await client.GetFromJsonAsync<JsonElement[]>("/api/eval/runs"))!);
            var item = Assert.Single(result.GetProperty("report").GetProperty("cases").EnumerateArray());
            Assert.Equal("report.pdf", item.GetProperty("expectedSourceFile").GetString());
        }
    }

    [PostgresFact]
    public async Task FeedbackListFiltersBeforeLimitAndUsesRatePolicy()
    {
        using var app = new DocMindWebFactory();
        using var client = app.CreateClient();
        using var scope = app.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var a = await store.EnsureDefaultNotebookAsync();
        var b = new Notebook { Title = "another", TenantId = a.TenantId };
        await store.SaveNotebookAsync(b);
        var up = await Vote(client, (await SeedThread(store, a.Id)).Answer, "up");
        var down = await Vote(client, (await SeedThread(store, a.Id)).Answer, "down");
        await Vote(client, (await SeedThread(store, b.Id)).Answer, "down");

        async Task<Guid[]> Read(string query) => (await client.GetFromJsonAsync<JsonElement[]>("/api/chat/feedback?" + query))!
            .Select(row => row.GetProperty("id").GetGuid()).ToArray();
        Assert.Equal(new[] { up }, await Read($"notebookId={a.Id}&vote=UP&limit=1"));
        Assert.Equal(new[] { down }, await Read($"notebookId={a.Id}&vote=down"));
        Assert.Empty(await Read($"notebookId={b.Id}&vote=up"));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/chat/feedback?vote=invalid")).StatusCode);
        var endpoint = Assert.Single(app.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>(), e => e.RoutePattern.RawText == "/api/chat/feedback");
        Assert.Equal("rag-api", endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName);
    }

    [PostgresFact]
    public async Task SessionHistoryReturnsOnlyTheVotedAssistantMessageFeedback()
    {
        using var app = new DocMindWebFactory();
        using var client = app.CreateClient();
        using var scope = app.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var book = await store.EnsureDefaultNotebookAsync();
        var thread = await SeedThread(store, book.Id);
        var otherThread = await SeedThread(store, book.Id);
        var id = await Vote(client, thread.Answer, "down");
        await Vote(client, otherThread.Answer, "up");
        var unvoted = new StoredChatMessage { SessionId = thread.Session, Role = "assistant", Content = "unvoted" };
        await store.SaveChatMessageAsync(unvoted);
        var url = $"/api/sessions/{thread.Session}/messages";
        var messages = (await client.GetFromJsonAsync<JsonElement[]>(url))!;
        var row = Assert.Single(messages, m => m.GetProperty("id").GetGuid() == thread.Answer);
        Assert.True(row.TryGetProperty("feedback", out var feedback));
        Assert.Equal(id, feedback.GetProperty("id").GetGuid());
        Assert.Equal("down", feedback.GetProperty("vote").GetString());
        Assert.Equal("checked", feedback.GetProperty("comment").GetString());
        Assert.NotEqual(default, feedback.GetProperty("updatedAtUtc").GetDateTimeOffset());
        Assert.All(messages.Where(m => m.GetProperty("id").GetGuid() != thread.Answer),
            m => Assert.Equal(JsonValueKind.Null, m.GetProperty("feedback").ValueKind));
        using var other = app.CreateClient();
        var token = scope.ServiceProvider.GetRequiredService<AuthTokenService>()
            .CreateSignedToken(new(null, Guid.NewGuid(), "Admin", "other", DateTimeOffset.UtcNow.AddMinutes(5)));
        other.DefaultRequestHeaders.Authorization = new("Bearer", token);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(url)).StatusCode);
    }

    [PostgresFact]
    public async Task VectorOnlyKeepsMeasuredZeroInCitation()
    {
        using var app = new DocMindWebFactory();
        using var scope = app.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var book = await store.EnsureDefaultNotebookAsync();
        var doc = new KnowledgeDocument { FileName = "a.md", ContentHash = "a", ContentType = "text/markdown",
            TenantId = book.TenantId, NotebookId = book.Id, Status = DocumentStatus.Indexed };
        var embedded = new float[1536];
        embedded[0] = 1;
        doc.Chunks.Add(new DocumentChunk { DocumentId = doc.Id, Content = "delivery terms", Embedding = embedded });
        await store.SaveAsync(doc);
        var query = new float[1536];
        query[1] = 1;
        var results = await ((IAgentDocumentStore)store).HybridAsync("delivery", query, 1, new(book.Id, doc.Id, null, null), true, default);
        Assert.Equal(0, Assert.Single(RagChatService.BuildCitations(results)).VectorScore);
    }

    private sealed class Planner() : DelegatingChatClient(new MockChatClient())
    {
        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                """{"steps":[{"tool":"search_documents","queries":["alpha","beta"]}]}""")));
    }

    private sealed class ParallelStub : IParallelRetrieval
    {
        private readonly RetrievalResult seed = new(Guid.NewGuid(), Guid.NewGuid(), "a.md", 0, "delivery terms", null, null, 0, 0, 0);
        public Task<(IReadOnlyList<RetrievalResult> Hits, RetrievalMetrics Metrics)> SearchAsync(
            string query, RetrievalScope scope, int topK, CancellationToken ct)
        {
            var hit = query == "alpha" ? seed with { VectorRanked = true, VectorScore = 0.2 }
                : seed with { LexicalRanked = true, LexicalScore = 0.5, VectorRanked = true, VectorScore = 0.7, RerankScore = 0.8 };
            return Task.FromResult<(IReadOnlyList<RetrievalResult>, RetrievalMetrics)>(([hit], new(0, 0, 1, "")));
        }
    }

    [PostgresFact]
    public async Task ParallelRetrievalMergesAllScoresForDuplicateChunk()
    {
        using var planner = new Planner();
        using var root = new DocMindWebFactory();
        using var app = root.WithWebHostBuilder(b => b.UseSetting("Rag:EnableAgentPlanner", "true")
            .UseSetting("Rag:FullContextMaxTokens", "0").ConfigureTestServices(s =>
            {
                s.AddKeyedSingleton<IChatClient>("bounded-retry", planner);
                s.AddSingleton<IParallelRetrieval>(new ParallelStub());
            }));
        using var scope = app.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var notebook = await sp.GetRequiredService<IDocumentStore>().EnsureDefaultNotebookAsync();
        var chat = sp.GetRequiredService<RagChatService>();
        await foreach (var item in chat.StreamAnswerAsync(new ChatRequest("delivery", NotebookId: notebook.Id), "Mock"))
        {
            if (item.Citations is null) continue;
            var hit = Assert.Single(item.Citations);
            Assert.Equal(0.7, hit.VectorScore);
            Assert.Equal(0.5, hit.LexicalScore);
            Assert.Equal(0.8, hit.RerankScore);
            return;
        }
        Assert.Fail("Missing citations event.");
    }
}
