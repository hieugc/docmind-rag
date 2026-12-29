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
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace DocMind.IntegrationTests;

public sealed class FeedbackLoopTests
{
    private const string Question = "quartz delivery terms";
    private const string Source = "supply.md";
    private const string Run = "/api/eval/feedback/run";

    private sealed class FixedRanker : IReranker
    {
        public bool IsEnabled => true;
        public Task<RerankOutcome> RerankAsync(string query, IReadOnlyList<RetrievalResult> candidates,
            int topK, CancellationToken ct = default)
            => Task.FromResult(new RerankOutcome(candidates.Take(topK).ToArray(), 1, true, false,
                Scores: candidates.ToDictionary(c => c.ChunkId, _ => 0.88)));
    }

    private static async Task<Guid> Seed(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var book = await store.EnsureDefaultNotebookAsync();
        using var generator = new MockEmbeddingGenerator(1536);
        var doc = new KnowledgeDocument
        {
            FileName = Source, ContentHash = Source, ContentType = "text/markdown",
            TenantId = book.TenantId, NotebookId = book.Id, Status = DocumentStatus.Indexed
        };
        var root = DocumentTreeBuilder.CreateRoot(doc);
        doc.Nodes.Add(root);
        doc.Chunks.Add(new DocumentChunk
        {
            DocumentId = doc.Id, NodeId = root.Id, Content = Question,
            Embedding = (await generator.GenerateVectorAsync(Question)).ToArray()
        });
        await store.SaveAsync(doc);
        return book.Id;
    }

    private static async Task<JsonElement[]> Ask(HttpClient client, Guid notebookId, string query = Question)
    {
        var response = await client.PostAsJsonAsync("/api/chat/stream", new { notebookId, query });
        response.EnsureSuccessStatusCode();
        var events = (await response.Content.ReadAsStringAsync()).Split('\n')
            .Where(s => s.StartsWith("data: ", StringComparison.Ordinal))
            .Select(s => JsonSerializer.Deserialize<JsonElement>(s[6..])).ToArray();
        Assert.Equal("done", events[^1].GetProperty("type").GetString());
        return events;
    }

    [Fact]
    public void ScoresDistinguishUnrankedEvidenceFromMeasuredZeroAndReadOldJson()
    {
        var hit = new RetrievalResult(Guid.NewGuid(), Guid.NewGuid(), Source, 0, Question, null, null, 0, 0, 0);
        var ranked = ReciprocalRankFusion.Fuse([hit], [], 1);
        var vector = Assert.Single(RagChatService.BuildCitations(ranked));
        var json = JsonSerializer.SerializeToElement(vector, JsonSerializerOptions.Web);
        Assert.True(json.TryGetProperty("vectorScore", out var score));
        Assert.Equal(0, score.GetDouble());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("lexicalScore").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("rerankScore").ValueKind);
        var legacy = JsonSerializer.Deserialize<Citation>("""{"index":1,"fileName":"old","score":0.5}""",
            JsonSerializerOptions.Web);
        Assert.Equal(0.5, legacy!.Score);
        Assert.Equal(JsonValueKind.Null, JsonSerializer.SerializeToElement(legacy, JsonSerializerOptions.Web)
            .GetProperty("vectorScore").ValueKind);
    }

    [PostgresFact]
    public async Task EnforcedModeProtectsVotesAndRestrictsEvaluationToAdmins()
    {
        using var app = new EnforcedAuthWebFactory();
        using var client = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/chat/feedback")).StatusCode);
        using var scope = app.Services.CreateScope();
        var token = scope.ServiceProvider.GetRequiredService<AuthTokenService>()
            .CreateSignedToken(new(null, Guid.NewGuid(), "User", "user", DateTimeOffset.UtcNow.AddMinutes(5)));
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(Run, Array.Empty<object>())).StatusCode);
    }

    [PostgresFact]
    public async Task UnpairedLegacyAnswerCanReceiveVotesButCannotGuessAnEvaluationQuestion()
    {
        using var app = new DocMindWebFactory();
        using var client = app.CreateClient();
        var book = await Seed(app.Services);
        using var scope = app.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        var session = new ChatSession { NotebookId = book, Title = "old" };
        await store.SaveChatSessionAsync(session);
        var answer = new StoredChatMessage { SessionId = session.Id, Role = "assistant", Content = "old answer" };
        await store.SaveChatMessageAsync(answer);
        var url = $"/api/chat/messages/{answer.Id}/feedback";
        var votes = await Task.WhenAll(client.PutAsJsonAsync(url, new { vote = "up" }),
            client.PutAsJsonAsync(url, new { vote = "down" }));
        foreach (var vote in votes) vote.EnsureSuccessStatusCode();
        var row = Assert.Single((await client.GetFromJsonAsync<JsonElement[]>("/api/chat/feedback"))!);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("query").ValueKind);
        var reviewed = new[] { new { feedbackId = row.GetProperty("id").GetGuid(), expectedSourceFile = Source } };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Run, reviewed)).StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>("/api/eval/runs"))!);
    }

    [PostgresFact]
    public async Task HybridAndRerankerScoresReachSseAndHistory()
    {
        using var root = new DocMindWebFactory();
        using var app = root.WithWebHostBuilder(b => b.UseSetting("Rag:FullContextMaxTokens", "0")
            .ConfigureTestServices(s => s.AddSingleton<IReranker>(new FixedRanker())));
        using var client = app.CreateClient();
        var events = await Ask(client, await Seed(app.Services));
        var citation = Assert.Single(events[0].GetProperty("citations").EnumerateArray());
        Assert.True(citation.TryGetProperty("vectorScore", out var vector));
        Assert.InRange(vector.GetDouble(), 0.99, 1);
        Assert.True(citation.GetProperty("lexicalScore").GetDouble() > 0);
        Assert.Equal(0.88, citation.GetProperty("rerankScore").GetDouble());
        Assert.True(citation.GetProperty("score").GetDouble() > 0);
        var session = events[^1].GetProperty("sessionId").GetGuid();
        var messages = await client.GetFromJsonAsync<JsonElement[]>($"/api/sessions/{session}/messages");
        var answer = messages![^1];
        Assert.Equal(answer.GetProperty("id").GetGuid(), events[^1].GetProperty("messageId").GetGuid());
        Assert.Equal(citation.GetRawText(), answer.GetProperty("citations")[0].GetRawText());
    }

    [PostgresFact]
    public async Task VotesAreTenantBoundReplaceableAndDeletedWithSession()
    {
        using var app = new DocMindWebFactory();
        using var client = app.CreateClient();
        var events = await Ask(client, await Seed(app.Services));
        var session = events[^1].GetProperty("sessionId").GetGuid();
        var messages = await client.GetFromJsonAsync<JsonElement[]>($"/api/sessions/{session}/messages");
        var message = messages![^1].GetProperty("id").GetGuid();
        var url = $"/api/chat/messages/{message}/feedback";
        var response = await client.PutAsJsonAsync(url, new { vote = "up" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(url, new { vote = "maybe" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(url, new { vote = "up", comment = new string('a', 2001) })).StatusCode);
        var user = messages[0].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"/api/chat/messages/{user}/feedback", new { vote = "up" })).StatusCode);
        (await client.PutAsJsonAsync(url, new { vote = "down", comment = "incorrect terms" })).EnsureSuccessStatusCode();
        var row = Assert.Single((await client.GetFromJsonAsync<JsonElement[]>("/api/chat/feedback"))!);
        Assert.Equal(id, row.GetProperty("id").GetGuid());
        Assert.Equal(message, row.GetProperty("messageId").GetGuid());
        Assert.Equal("down", row.GetProperty("vote").GetString());
        Assert.Equal("incorrect terms", row.GetProperty("comment").GetString());
        Assert.Equal(Question, row.GetProperty("query").GetString());
        Assert.NotEqual(default, row.GetProperty("updatedAtUtc").GetDateTimeOffset());

        using var other = app.CreateClient();
        using var scope = app.Services.CreateScope();
        var token = scope.ServiceProvider.GetRequiredService<AuthTokenService>()
            .CreateSignedToken(new(null, Guid.NewGuid(), "Admin", "other", DateTimeOffset.UtcNow.AddMinutes(5)));
        other.DefaultRequestHeaders.Authorization = new("Bearer", token);
        Assert.Empty((await other.GetFromJsonAsync<JsonElement[]>("/api/chat/feedback"))!);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PutAsJsonAsync(url, new { vote = "up" })).StatusCode);
        var foreign = await other.PostAsJsonAsync(Run, new[] { new { feedbackId = id, expectedSourceFile = Source } });
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        (await client.DeleteAsync($"/api/sessions/{session}")).EnsureSuccessStatusCode();
        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>("/api/chat/feedback"))!);
    }

    [PostgresFact]
    public async Task OnlySelectedReviewedVotesBecomePersistedMockEvalCases()
    {
        using var app = new DocMindWebFactory();
        using var client = app.CreateClient();
        var book = await Seed(app.Services);
        async Task<Guid> Vote(string text, string vote)
        {
            var done = (await Ask(client, book, text))[^1];
            Assert.True(done.TryGetProperty("messageId", out var id));
            var reply = await client.PutAsJsonAsync($"/api/chat/messages/{id.GetGuid()}/feedback",
                new { vote, comment = "not a reference answer" });
            reply.EnsureSuccessStatusCode();
            return (await reply.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }

        await Vote("unselected delivery", "up");
        var selected = await Vote(Question, "down");
        Assert.Empty((await client.GetFromJsonAsync<JsonElement[]>("/api/eval/runs"))!);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Run, Array.Empty<object>())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Run, new[] { new { feedbackId = selected } })).StatusCode);
        var request = new[] { new { feedbackId = selected, expectedSourceFile = Source, expectedKeywords = new[] { "quartz" } } };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Run, request.Concat(request))).StatusCode);
        var missing = new[] { new { feedbackId = selected, expectedSourceFile = "missing.pdf" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Run, missing)).StatusCode);
        var response = await client.PostAsJsonAsync(Run, request);
        response.EnsureSuccessStatusCode();
        var report = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Mock", report.GetProperty("provider").GetString());
        var run = Assert.Single((await client.GetFromJsonAsync<JsonElement[]>("/api/eval/runs"))!);
        Assert.Equal(report.GetProperty("runId").GetGuid(), run.GetProperty("id").GetGuid());
        var result = Assert.Single(run.GetProperty("report").GetProperty("cases").EnumerateArray());
        Assert.Equal(selected, result.GetProperty("feedbackId").GetGuid());
        Assert.Equal(Question, result.GetProperty("query").GetString());
        Assert.Equal(Source, result.GetProperty("expectedSourceFile").GetString());
        Assert.True(result.GetProperty("hitAtK").GetBoolean());
    }
}
