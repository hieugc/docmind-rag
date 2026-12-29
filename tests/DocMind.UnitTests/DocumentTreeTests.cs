using System.Collections.Frozen;
using System.Reflection;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocMind.UnitTests;

public sealed class DocumentTreeTests
{
    [Fact]
    public void TreePathsAreStableAndSiblingScopesRequireWholePathLabels()
    {
        var document = new KnowledgeDocument { FileName = "guide.md", ContentType = "text/markdown", ContentHash = "fixture" };
        var parent = new DocumentBranch("part-1", DocumentNodeType.Chapter, "Chapter 1");
        var child = new DocumentBranch("section", DocumentNodeType.Section, "Introduction");
        var sibling = new DocumentBranch("part-10", DocumentNodeType.Chapter, "Chapter 10");
        var segment = new ParsedSegment("Intro", null, "Introduction", TreePath: [parent, child]);
        var tree = new DocumentTreeBuilder(document);
        var childId = tree.Add(segment, 0);
        var neighbor = tree.Add(new ParsedSegment("Neighbor", null, "Chapter 10", TreePath: [sibling]), 1);
        var nodes = tree.Build().ToDictionary(node => node.Id);

        Assert.Equal(childId, new DocumentTreeBuilder(document).Add(segment, 0));
        Assert.True(DocumentTreeContext.IsWithin(nodes[childId].Path, nodes[nodes[childId].ParentId!.Value].Path));
        Assert.False(DocumentTreeContext.IsWithin(nodes[childId].Path, nodes[neighbor].Path));
        Assert.False(DocumentTreeContext.IsWithin("doc.part_10.item_1", "doc.part_1"));
        Assert.Equal(new HashSet<Guid> { childId, nodes[childId].ParentId!.Value, document.Id },
            DocumentTreeContext.AncestorIds(nodes.Values, [childId]));
    }

    [Fact]
    public void ExpansionUsesOnlyScopedEvidenceWithinTheParentSubtree()
    {
        var doc = new KnowledgeDocument { FileName = "handbook.pdf", ContentType = "application/pdf", ContentHash = "fixture" };
        var source = new DocumentSourceMeta(Page: 2, FigureIndex: 1);
        var builder = new DocumentTreeBuilder(doc);
        var figure = builder.Add(new ParsedSegment("Diagram evidence", 2, "Figure", SourceMeta: source), 0);
        var sibling = builder.Add(new ParsedSegment("Page prose", 2, "Page 2"), 1);
        var otherPage = builder.Add(new ParsedSegment("Unrelated page", 10, "Page 10"), 2);
        RetrievalResult Hit(Guid node, string text, int order) =>
            new(Guid.NewGuid(), doc.Id, doc.FileName, order, text, null, 2, 0, 0, 0, NodeId: node);
        var first = Hit(figure, "Diagram evidence", 0);
        var allowed = Hit(sibling, "Page prose", 1);
        var forbidden = Hit(otherPage, "Unrelated page", 2);

        var expanded = DocumentTreeContext.Expand([first], builder.Build(), [allowed, forbidden], 3);
        Assert.Equal(new[] { first.ChunkId, allowed.ChunkId }, expanded.Select(hit => hit.ChunkId));
        Assert.Contains("Page 2 / Figure", expanded[0].Breadcrumb);
        Assert.Single(DocumentTreeContext.Expand([first], builder.Build(), [forbidden], 3));
    }

    [Fact]
    public void IsDeferredSummaryNode_IncludesSectionAndExcludesOcrAndRoot()
    {
        var tenantId = Guid.NewGuid();
        var notebookId = Guid.NewGuid();
        var docId = Guid.NewGuid();
        var root = new DocumentNode { Id = docId, DocumentId = docId, TenantId = tenantId, NotebookId = notebookId, Depth = 0, OrderIndex = 0, NodeType = DocumentNodeType.Document, Title = "doc.md", Path = "doc" };
        var section = new DocumentNode { Id = Guid.NewGuid(), DocumentId = docId, TenantId = tenantId, NotebookId = notebookId, Depth = 1, OrderIndex = 1, NodeType = DocumentNodeType.Section, Title = "Architecture", Path = "doc.s1" };
        var ocrSection = new DocumentNode { Id = Guid.NewGuid(), DocumentId = docId, TenantId = tenantId, NotebookId = notebookId, Depth = 1, OrderIndex = 2, NodeType = DocumentNodeType.Section, Title = "ocr", Path = "doc.s2" };
        var chapter = new DocumentNode { Id = Guid.NewGuid(), DocumentId = docId, TenantId = tenantId, NotebookId = notebookId, Depth = 1, OrderIndex = 3, NodeType = DocumentNodeType.Chapter, Title = "Ch 1", Path = "doc.c1" };

        Assert.False(DocumentTreeSummaryService.IsDeferredSummaryNode(root));
        Assert.True(DocumentTreeSummaryService.IsDeferredSummaryNode(section));
        Assert.False(DocumentTreeSummaryService.IsDeferredSummaryNode(ocrSection));
        Assert.True(DocumentTreeSummaryService.IsDeferredSummaryNode(chapter));
    }

    [Fact]
    public async Task GenerateSummary_InternalTimeout_ThrowsTimeoutExceptionRatherThanCancellation()
    {
        var docId = Guid.NewGuid();
        var root = new DocumentNode { Id = docId, DocumentId = docId, TenantId = Guid.NewGuid(), NotebookId = Guid.NewGuid(), Depth = 0, OrderIndex = 0, NodeType = DocumentNodeType.Document, Title = "doc.md", Path = "doc" };
        var chunk = new DocumentChunk { Id = Guid.NewGuid(), DocumentId = docId, NodeId = docId, ChunkIndex = 0, Content = "Sample content" };
        var promptSource = new StaticPromptSource();
        var prompts = new PromptSession(promptSource, NullLogger<PromptSession>.Instance, "Mock", "Mock");
        var hangingChat = new HangingChatClient();
        var service = new DocumentTreeSummaryService(
            hangingChat,
            new StubEmbeddingGenerator(),
            useMock: false,
            prompts,
            callTimeout: TimeSpan.FromMilliseconds(20));

        await Assert.ThrowsAsync<TimeoutException>(() => service.SummarizeRootOnlyAsync([root], [chunk], CancellationToken.None));
    }

    private sealed class StaticPromptSource : IPromptSource
    {
        public Task<FrozenDictionary<string, PromptVersion>> ReadAsync(CancellationToken ct)
        {
            var template = new PromptTemplate("Summarize.");
            var version = new PromptVersion("tree.summary", 1, template.ValidateAndHash("tree.summary"), 1, template);
            return Task.FromResult(new Dictionary<string, PromptVersion> { ["tree.summary"] = version }.ToFrozenDictionary());
        }
    }

    private sealed class HangingChatClient : IChatClient
    {
        public ChatClientMetadata Metadata => new("hanging");
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new ChatResponse([]);
        }
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            yield break;
        }
    }

    private sealed class StubEmbeddingGenerator : Microsoft.Extensions.AI.IEmbeddingGenerator<string, Microsoft.Extensions.AI.Embedding<float>>
    {
        public Microsoft.Extensions.AI.EmbeddingGeneratorMetadata Metadata => new("stub");
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
        public Task<Microsoft.Extensions.AI.GeneratedEmbeddings<Microsoft.Extensions.AI.Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, Microsoft.Extensions.AI.EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new Microsoft.Extensions.AI.GeneratedEmbeddings<Microsoft.Extensions.AI.Embedding<float>>(
                values.Select(_ => new Microsoft.Extensions.AI.Embedding<float>(new float[1536]))));
    }
}
