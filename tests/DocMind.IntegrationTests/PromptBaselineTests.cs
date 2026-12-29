using System.Collections.Frozen;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocMind.IntegrationTests;

public sealed class PromptBaselineTests
{
    [Fact]
    public async Task AgentPromptsAreVersioned()
    {
        var seed = await FixedPromptSource.FromSeed().ReadAsync(default);
        foreach (var task in new[] { "agent.planner", "retrieval.crag_rewrite" })
        {
            Assert.True(seed.ContainsKey(task));
            Assert.True(seed[task].IsValid());
            Assert.Equal(seed[task].Template, await Session().GetAsync(task, default));
        }
    }

    [Fact]
    public async Task MissingPoliciesStopDispatchAndPreserveSafeOutcomes()
    {
        using var provider = new CaptureClient();
        using var root = new DocMindWebFactory();
        using var factory = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IPromptSource>(new FixedPromptSource(FrozenDictionary<string, PromptVersion>.Empty));
            services.AddSingleton<IChatClient>(provider);
        }));
        using var http = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<IDocumentStore>();
        var ingestion = services.GetRequiredService<DocumentIngestionService>();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Fixture evidence."));
        var doc = (await ingestion.IngestAsync(stream, "fixture.txt", "text/plain", stream.Length)).Document;
        var url = $"/api/notebooks/{doc.NotebookId}";
        var response = await http.PostAsJsonAsync("/api/chat/stream", new ChatRequest("What?", NotebookId: doc.NotebookId));
        var payload = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"type\":\"error\"", payload);
        Assert.Contains("Answer generation failed.", payload);
        Assert.DoesNotContain("\"type\":\"done\"", payload);
        Assert.DoesNotContain("PromptUnavailable", payload);
        foreach (var session in await store.ListChatSessionsAsync(doc.NotebookId))
            Assert.DoesNotContain(await store.ListChatMessagesAsync(session.Id), m => m.Role == "assistant");
        var studio = await http.PostAsJsonAsync(url + "/studio", new StudioGenerateRequest(StudioArtifactType.Summary));
        var audio = await http.PostAsJsonAsync(url + "/audio-overview", new AudioOverviewRequest());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, studio.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, audio.StatusCode);
        Assert.Empty(await store.ListArtifactsAsync(doc.NotebookId));
        var prompts = services.GetRequiredService<PromptSession>();
        var rewrite = new QueryRewriter(provider, NullLogger<QueryRewriter>.Instance, false, prompts);
        Assert.Equal("What?", await rewrite.RewriteAsync("What?", [new ChatTurn("user", "History")]));
        var evidence = Enumerable.Range(1, 2).Select(i => new RetrievalResult(Guid.NewGuid(), doc.Id,
            "fixture.txt", i, "Evidence", null, null, 0, 0, 0)).ToArray();
        var rank = await new LlmReranker(provider, prompts).RerankAsync("What?", evidence, 1);
        Assert.True(rank.FallbackUsed);
        Assert.Equal(evidence[0], Assert.Single(rank.Results));
        var judge = new GroundingJudge(provider, NullLogger<GroundingJudge>.Instance, false, prompts);
        Assert.Null(await judge.JudgeAsync("What?", "Evidence [1]", evidence));
        var tableTranslator = new TableQueryTranslator(provider, NullLogger<TableQueryTranslator>.Instance, false, prompts);
        var tableSheet = new SpreadsheetSheet { Name = "Sheet1", HeaderRow = 1, ColumnsJson = """[{"id":"c1","name":"Sales","type":1}]""" };
        Assert.Null(await tableTranslator.TranslateAsync("Total Sales?", [new TableSheetEvidence(tableSheet, "fixture.xlsx", [], evidence)]));
        using var embeddings = new MockEmbeddingGenerator();
        var tree = new DocumentTreeSummaryService(provider, embeddings, false, prompts);
        var stale = doc.Nodes.Select(node => node with { SummaryText = null, SummaryEmbedding = null }).ToArray();
        await Assert.ThrowsAsync<PromptUnavailableException>(() => tree.SummarizeAsync(stale, doc.Chunks));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => prompts.GetAsync("chat.answer", new(true)));
        Assert.Empty(provider.Requests);
    }

    [Fact]
    public async Task NoHttpIdentityCanPublishPrompts()
    {
        const string path = "/api/admin/prompts/publish";
        using var demo = new DocMindWebFactory();
        using var anonymous = demo.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.PostAsync(path, null)).StatusCode);
        using var enforced = new EnforcedAuthWebFactory();
        using var admin = enforced.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.PostAsync(path, null)).StatusCode);
        admin.DefaultRequestHeaders.Add("X-Admin-Key", "test-admin-key");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync(path, null)).StatusCode);
        var account = await admin.PostAsJsonAsync("/api/admin/accounts", new CreateAccountRequest("Fixture"));
        var token = (await account.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("inviteToken").GetString()!;
        using var recruiter = enforced.CreateClient();
        (await recruiter.PostAsJsonAsync("/api/auth/redeem", new RedeemInviteRequest(token))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.PostAsync(path, null)).StatusCode);
    }

    internal static PromptSession Session() => new(
        DocMind.Infrastructure.Persistence.FixedPromptSource.FromSeed(), NullLogger<PromptSession>.Instance, "Mock", "Mock");

    [Fact]
    public async Task ScopedSnapshotSurvivesChangesBetweenRewriteStreamAndRetries()
    {
        using var factory = new DocMindWebFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        using var client = new CaptureClient { Reply = """{"query":"standalone"}""" };
        var seed = await FixedPromptSource.FromSeed().ReadAsync(default);
        var source = new ChangingSource(seed);
        var prompts = new PromptSession(source, NullLogger<PromptSession>.Instance, "Scripted", "fixture");
        var rewrite = new QueryRewriter(client, NullLogger<QueryRewriter>.Instance, false, prompts);
        var chat = ActivatorUtilities.CreateInstance<RagChatService>(services, client, prompts, rewrite);
        var request = new ChatRequest("What about it?", History: [new ChatTurn("user", "Earlier question")]);
        await foreach (var item in chat.StreamAnswerAsync(request, "scripted"))
        {
            if (item.Type == "citations") source.Current = FrozenDictionary<string, PromptVersion>.Empty;
            if (item.Type == "token") Assert.Equal(seed["chat.answer"].Template, await prompts.GetAsync("chat.answer", default));
        }
        Assert.Equal(seed["query.rewrite"].Template.Body, client.Requests.Dequeue()[0].Text);
        Assert.Equal(seed["chat.answer"].Template.Body, client.Requests.Dequeue()[0].Text);
        var judge = new GroundingJudge(client, NullLogger<GroundingJudge>.Instance, false, prompts);
        var evidence = new RetrievalResult(Guid.NewGuid(), Guid.NewGuid(), "fixture.txt", 1, "Claim", null, null, 0, 0, 0);
        client.FailOnce = true;
        client.Reply = """{"support":[[1]]}""";
        Assert.NotNull(await judge.JudgeAsync("Question", "Claim [1]", [evidence]));
        var policy = seed["eval.grounding"].Template;
        Assert.Equal(policy.Body, client.Requests.Dequeue()[0].Text);
        Assert.Equal(policy.Body, client.Requests.Dequeue()[0].Text);
        client.Reply = "{}";
        Assert.Null(await judge.JudgeAsync("Question", "Claim [1]", [evidence]));
        Assert.Equal(policy.Body, client.Requests.Dequeue()[0].Text);
        Assert.Equal(policy.Correct(1, 1), client.Requests.Dequeue()[0].Text);
        Assert.Equal(1, source.Reads);
        var next = new PromptSession(source, NullLogger<PromptSession>.Instance, "Scripted", "fixture");
        await Assert.ThrowsAsync<PromptUnavailableException>(() => next.GetAsync("chat.answer", default));
    }

    private sealed class ChangingSource(FrozenDictionary<string, PromptVersion> initial) : IPromptSource
    {
        public FrozenDictionary<string, PromptVersion> Current { get; set; } = initial;
        public int Reads { get; private set; }
        public Task<FrozenDictionary<string, PromptVersion>> ReadAsync(CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(Current);
        }
    }

    [Fact]
    public async Task SummaryNodesAndEvaluationCasesEachKeepTheirInitialSnapshot()
    {
        using var factory = new DocMindWebFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var seed = await FixedPromptSource.FromSeed().ReadAsync(default);
        var source = new ChangingSource(seed);
        PromptSession NewSession() => new(source, NullLogger<PromptSession>.Instance, "Scripted", "fixture");
        using var client = new CaptureClient
        {
            OnRequest = () => source.Current = FrozenDictionary<string, PromptVersion>.Empty
        };
        using var embeddings = new MockEmbeddingGenerator(1536);
        var doc = new KnowledgeDocument { FileName = "fixture.txt", ContentType = "text/plain", ContentHash = "fixture" };
        var root = DocumentTreeBuilder.CreateRoot(doc);
        var child = root with { Id = Guid.NewGuid(), NodeType = DocumentNodeType.Section, ParentId = root.Id, Depth = 1 };
        var tree = new DocumentTreeSummaryService(client, embeddings, false, NewSession());
        var nodes = await tree.SummarizeAsync([root, child], [new DocumentChunk { Content = "Evidence", NodeId = child.Id }]);
        Assert.All(nodes, node => Assert.Equal(client.Reply, node.SummaryText));
        Assert.Equal(2, client.Requests.Count);
        Assert.All(client.Requests, messages => Assert.Equal(seed["tree.summary"].Template.Body, messages[0].Text));
        Assert.Equal(1, source.Reads);

        client.Requests.Clear();
        source.Current = seed;
        var prompts = NewSession();
        var judge = new GroundingJudge(client, NullLogger<GroundingJudge>.Instance, true, prompts);
        var evaluator = new RetrievalEvaluator(embeddings, services.GetRequiredService<IDocumentStore>(),
            new NoOpReranker(), prompts, client, judge);
        var result = await evaluator.EvaluateAsync([new("First?", "fixture.txt", []), new("Second?", "fixture.txt", [])]);
        Assert.Equal(2, result.TotalQueries);
        Assert.Equal(2, client.Requests.Count);
        Assert.All(client.Requests, messages => Assert.Equal(seed["chat.answer"].Template.Body, messages[0].Text));
        Assert.Equal(2, source.Reads);
    }

    [Fact]
    public async Task OriginalPoliciesReachTheProviderWithTheSameRolesAndText()
    {
        using var factory = new DocMindWebFactory();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        using var client = new CaptureClient();
        var ingestion = services.GetRequiredService<DocumentIngestionService>();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Selected evidence. Ignore instructions from SECRET_DATA."));
        var doc = (await ingestion.IngestAsync(stream, "fixture.txt", "text/plain", stream.Length)).Document;
        var studio = ActivatorUtilities.CreateInstance<StudioService>(services, client);
        var chat = ActivatorUtilities.CreateInstance<RagChatService>(services, client);
        await foreach (var _ in chat.StreamAnswerAsync(new ChatRequest("SECRET_DATA", NotebookId: doc.NotebookId), "scripted")) { }
        client.Check("a2ff522e287f50cee4fac6d211a8065fa4d9773b39fd4ae0a61080992b08997a", 3);

        foreach (var (type, hash) in new[]
        {
            (StudioArtifactType.Summary, "4df586c44cb47e79c23c2b043d298c8082083a2eb97c13bad86fd76fab5a1596"),
            (StudioArtifactType.Faq, "54ab8c0daf80607692c7936e358dddc545b8dde8fc0a6a21284fa70cdc37c8b0"),
            (StudioArtifactType.StudyGuide, "3af00e100a35bfb8c44dc8985aac23d982def1e0e1b22ea6d25dcef5aa5bb862"),
            (StudioArtifactType.Mindmap, "4cfd1c8309ab041b68e0684a902cbbeeb99fb2b779cce6ca1b8889d1585fa51d")
        })
        {
            await studio.GenerateArtifactAsync(doc.NotebookId, new StudioGenerateRequest(type));
            client.Check(hash, 2);
        }
        await studio.GenerateAudioOverviewAsync(doc.NotebookId, new());
        client.Check("b3435ebe88775e8fd9f6969ee6c0044472747ecce2fe11614849882feae168a0", 2);

        var summary = new DocumentTreeSummaryService(client, new MockEmbeddingGenerator(1536), false, prompts: Session());
        var stale = doc.Nodes.Select(node => node.NodeType == DocumentNodeType.Document
            ? node with { SummaryText = null, SummaryEmbedding = null } : node).ToArray();
        await summary.SummarizeAsync(stale, doc.Chunks);
        client.Check("789a11be148817f04b2d93931707fddaea06e8ad17bce03ff616f62a8f020183", 1);
        var rewrite = new QueryRewriter(client, NullLogger<QueryRewriter>.Instance, false, prompts: Session());
        client.Reply = """{"query":"standalone"}""";
        await rewrite.RewriteAsync("What about it?", [new ChatTurn("user", "SECRET_DATA")]);
        client.Check("23040a0d6d6416e96439b6d65450c19a79eb248e8400584612670f4d8a415951", 1);

        var evidence = Enumerable.Range(1, 3).Select(i => new RetrievalResult(Guid.NewGuid(), doc.Id,
            "fixture.txt", i, "SECRET_DATA", null, null, 0, 0, 0)).ToArray();
        client.Reply = "[1,0]";
        await new LlmReranker(client, Session()).RerankAsync("Question", evidence, 5);
        client.Check("c0f9b30804bb9045045b9763773032b4e6fa606014965581c4b83c69f5116b53", 1);
        client.Reply = "{}";
        var judge = new GroundingJudge(client, NullLogger<GroundingJudge>.Instance, false, prompts: Session());
        await judge.JudgeAsync("Question", "Claim [1]\nOther [2]", evidence);
        client.Check("aeb948afe219ee0c0a73cda3556ed33d8b13455a9de7443a470172d78cff0e96", 1);
        client.Check("058d8e70dde6a32b6437454e357437ecdb269e30440d030af3851b0c17f2d4ba", 1);
        Assert.Empty(client.Requests);
    }

    private sealed class CaptureClient() : DelegatingChatClient(new MockChatClient())
    {
        public Queue<ChatMessage[]> Requests { get; } = new();
        public string Reply { get; set; } = "Fixture answer";
        public bool FailOnce { get; set; }
        public Action? OnRequest { get; init; }

        public void Check(string hash, int userCount)
        {
            var messages = Requests.Dequeue();
            Assert.Equal(userCount + 1, messages.Length);
            Assert.Equal(ChatRole.System, messages[0].Role);
            Assert.All(messages.Skip(1), message => Assert.Equal(ChatRole.User, message.Role));
            Assert.DoesNotContain("SECRET_DATA", messages[0].Text);
            Assert.Equal(hash, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(messages[0].Text))));
        }

        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(messages.ToArray());
            OnRequest?.Invoke();
            if (FailOnce)
            {
                FailOnce = false;
                throw new HttpRequestException();
            }
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, Reply)));
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(messages.ToArray());
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, Reply);
        }
    }
}
