using System.Runtime.CompilerServices;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocMind.IntegrationTests;

public sealed partial class V3Wave1And2ATests
{
    private sealed class Fixture : IDisposable
    {
        private readonly TestPostgresDatabase _database = TestPostgresDatabase.Create();
        public MutableTenantContext Tenant { get; } = new();
        public DocMindDbContext Db { get; }
        public PostgresDocumentStore Store { get; }
        public MockEmbeddingGenerator Embeddings { get; } = new();
        public PromptSession Prompts { get; } = new(FixedPromptSource.FromSeed(), NullLogger<PromptSession>.Instance, "Mock", "Mock");

        public Fixture()
        {
            Tenant.Set(Guid.NewGuid(), null, "System", true);
            var options = new DbContextOptionsBuilder<DocMindDbContext>()
                .UseNpgsql(_database.ConnectionString, postgres => postgres.UseVector()).Options;
            Db = new DocMindDbContext(options, Tenant);
            Store = new PostgresDocumentStore(Db, Tenant);
        }

        public RagChatService Chat(ScriptedChat client, int budget, IReranker? reranker = null,
            IParallelRetrieval? parallel = null, IStructuredTableQueryService? tables = null)
            => new(Embeddings, client, Store, reranker ?? new NoOpReranker(), Tenant, Prompts,
                Store, tableQuery: tables, ragPolicy: new RagContextPolicy(FullContextMaxTokens: budget),
                agentPlanner: new AgentPlanner(client, Prompts), parallel: parallel);

        public void Dispose()
        {
            Embeddings.Dispose();
            Db.Dispose();
            _database.Dispose();
        }
    }

    private sealed class ScriptedChat(string response) : DelegatingChatClient(new MockChatClient())
    {
        public int Calls { get; private set; }
        public List<string> Requests { get; } = [];
        public int Streams { get; private set; }
        public string References { get; private set; } = "";

        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            Requests.Add(messages.Last().Text);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, response)));
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Streams++;
            References = messages.ElementAt(1).Text;
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Tổng quan [1] [2] [3] [4] [5]");
        }
    }

    private static KnowledgeDocument Document(Notebook notebook, string name) => new()
    {
        TenantId = notebook.TenantId, NotebookId = notebook.Id, FileName = name,
        ContentType = "application/octet-stream", ContentHash = Guid.NewGuid().ToString("N"),
        LogicalDocKey = name.ToUpperInvariant(), Status = DocumentStatus.Indexed
    };

    private static async Task<(IReadOnlyList<Citation> Citations, RetrievalMetrics Metrics, string Text)> AskAsync(
        RagChatService chat, ChatRequest request)
    {
        var events = new List<ChatStreamEvent>();
        await foreach (var item in chat.StreamAnswerAsync(request, "Mock")) events.Add(item);
        Assert.DoesNotContain(events, e => e.Type == "error");
        var citations = Assert.Single(events, e => e.Type == "citations");
        return (citations.Citations!, Assert.Single(events, e => e.Type == "done").Metrics!,
            string.Concat(events.Select(e => e.Delta)));
    }
}
