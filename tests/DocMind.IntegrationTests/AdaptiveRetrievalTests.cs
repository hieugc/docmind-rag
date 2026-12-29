using System.Runtime.CompilerServices;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.AI;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace DocMind.IntegrationTests;

public sealed class AdaptiveRetrievalTests
{
    private sealed class Planner(string plan) : DelegatingChatClient(new MockChatClient())
    {
        public int Calls;
        public int Tools;
        public string Evidence = "";
        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (plan == "native")
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("id1", "search_documents", new Dictionary<string, object?>
                    {
                        ["queries"] = new[] { "VAT" }, ["fileName"] = "b-2025-Q2.pdf"
                    })
                ])));
            }
            Tools = Math.Max(Tools, options?.Tools?.Count ?? 0);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant,
                Calls == 1 ? plan : """{"query":"unfindable"}""")));
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Evidence = messages.ElementAt(1).Text;
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Result [1]");
        }
    }

    private sealed class Table(Guid id) : IStructuredTableQueryService
    {
        public Task<StructuredTableAnswer?> TryAnswerAsync(string query, RetrievalScope scope, CancellationToken ct = default)
            => Task.FromResult<StructuredTableAnswer?>(new("SUM(Price) = 12.34 [1]",
                [new RetrievalResult(Guid.NewGuid(), id, "a.xlsx", 0, "rows 2–3", null, null, 0, 0, 1)]));
    }

    private static async Task<(IReadOnlyList<Citation> Hits, string Data, int Calls, int Tools)> Run(
        string plan, bool useTable = false, bool missing = false, int topK = 1)
    {
        using var client = new Planner(plan);
        using var root = new DocMindWebFactory();
        using var app = root.WithWebHostBuilder(b => b.UseSetting("Rag:EnableAgentPlanner", "true")
            .UseSetting("Rag:FullContextMaxTokens", "0").ConfigureTestServices(s =>
            {
                s.AddKeyedSingleton<IChatClient>("bounded-retry", client);
                s.AddSingleton<IChatClient>(client);
            }));
        using var services = app.Services.CreateScope();
        var sp = services.ServiceProvider;
        var store = sp.GetRequiredService<IDocumentStore>();
        var book = await store.EnsureDefaultNotebookAsync();
        var ids = new List<Guid>();
        foreach (var file in new[] { "a.xlsx", "b-2025-Q2.pdf", "c.pdf", "outside.pdf" })
        {
            var doc = new KnowledgeDocument { FileName = file, ContentHash = file, ContentType = "test",
                TenantId = book.TenantId, NotebookId = book.Id, Status = DocumentStatus.Indexed };
            var rootNode = DocumentTreeBuilder.CreateRoot(doc) with
            {
                SummaryText = "Summary of " + file,
                SourceMetaJson = DocumentSourceMeta.Serialize(new DocumentSourceMeta(Category: "Finance", Tags: ["quote"]))
            };
            doc.Nodes.Add(rootNode);
            doc.Chunks.Add(new DocumentChunk { DocumentId = doc.Id, NodeId = rootNode.Id, PageNumber = 3,
                Content = missing && file == "c.pdf" ? "desert" : "VAT terms for " + file });
            await store.SaveAsync(doc);
            if (file != "outside.pdf") ids.Add(doc.Id);
        }
        var chat = useTable ? ActivatorUtilities.CreateInstance<RagChatService>(sp, new Table(ids[0]))
            : sp.GetRequiredService<RagChatService>();
        IReadOnlyList<Citation> hits = [];
        await foreach (var item in chat.StreamAnswerAsync(new ChatRequest("VAT", NotebookId: book.Id,
            DocumentIds: ids, TopK: topK), "Mock"))
            if (item.Citations is not null) hits = item.Citations;
        Assert.DoesNotContain("outside.pdf", client.Evidence);
        return (hits, client.Evidence, client.Calls, client.Tools);
    }

    [PostgresFact]
    public async Task NativeCallUsesValidatedScopeAndEmptyFilterRecoversWithinSelection()
    {
        var native = await Run("native", topK: 3);
        Assert.Equal("b-2025-Q2.pdf", Assert.Single(native.Hits).FileName);
        var narrow = await Run("""{"steps":[{"tool":"search_documents","page":99}]}""", topK: 3);
        Assert.Equal(3, narrow.Hits.Count);
        Assert.DoesNotContain(narrow.Hits, h => h.FileName == "outside.pdf");
    }

    [PostgresFact]
    public async Task OneAnswerCombinesExactDataWithFilteredTerms()
    {
        var result = await Run("""{"steps":[{"tool":"query_tables","query":"SUM(Price)"},{"tool":"search_documents","query":"VAT","fileName":"b-2025-Q2.pdf"}]}""", true);
        Assert.Contains("SUM(Price) = 12.34", result.Data);
        Assert.Contains("VAT terms for b-2025-Q2.pdf", result.Data);
        Assert.Equal(3, result.Tools);
    }

    [PostgresFact]
    public async Task OverviewIncludesEveryScopedRootEvenWithoutSummaryEmbeddings()
    {
        var result = await Run("""{"steps":[{"tool":"get_document_overview"}]}""");
        Assert.Equal(3, result.Hits.Select(h => h.DocumentId).Distinct().Count());
        foreach (var file in new[] { "a.xlsx", "b-2025-Q2.pdf", "c.pdf" }) Assert.Contains("Summary of " + file, result.Data);
    }

    [PostgresFact]
    public async Task MetadataNarrowsParallelSearchBeforeRanking()
    {
        var result = await Run("""{"steps":[{"tool":"search_documents","queries":["VAT","terms"],"year":2025,"quarter":2,"page":3,"category":"Finance","tags":["quote"]}]}""", topK: 3);
        Assert.Equal("b-2025-Q2.pdf", Assert.Single(result.Hits).FileName);
        Assert.Equal(1, result.Calls);
    }

    [PostgresFact]
    public async Task MissingSourceGetsOnlyOneRewriteAndCoverageNotice()
    {
        var result = await Run("""{"steps":[{"tool":"search_documents","query":"VAT"}]}""", missing: true, topK: 3);
        Assert.Equal(2, result.Calls);
        Assert.Contains("<coverage_notice>", result.Data);
        Assert.Contains("c.pdf", result.Data);
        Assert.DoesNotContain(result.Hits, h => h.FileName == "c.pdf");
    }
}
