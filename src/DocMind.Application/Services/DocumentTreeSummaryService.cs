using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using Microsoft.Extensions.AI;

namespace DocMind.Application.Services;

public sealed class DocumentTreeSummaryService(
    IChatClient chat,
    IEmbeddingGenerator<string, Embedding<float>> embeddings,
    bool useMock,
    PromptSession prompts,
    EmbeddingPolicy? embeddingPolicy = null,
    RagContextPolicy? ragPolicy = null,
    Func<CancellationToken, ValueTask<bool>>? isMockResolver = null,
    TimeProvider? timeProvider = null)
{
    private const int MaxInputChars = 6000;
    private const int MaxOutputChars = 1000;
    private const int MaxRateLimitAttempts = 6;

    public async Task<IReadOnlyList<DocumentNode>> SummarizeAsync(
        IReadOnlyList<DocumentNode> nodes, IReadOnlyList<DocumentChunk> chunks, CancellationToken ct = default)
    {
        var children = nodes.ToLookup(node => node.ParentId);
        var directEvidence = chunks.ToLookup(chunk => chunk.NodeId);
        var prepared = new Dictionary<Guid, DocumentNode>();
        var evidenceByNode = new Dictionary<Guid, string>();
        var pendingEmbeddings = new List<(DocumentNode Node, string Summary)>();

        foreach (var node in nodes.OrderByDescending(node => node.Depth).ThenBy(node => node.OrderIndex))
        {
            ct.ThrowIfCancellationRequested();
            var evidence = new StringBuilder();
            foreach (var chunk in directEvidence[node.Id].OrderBy(chunk => chunk.ChunkIndex))
                AppendBounded(evidence, chunk.Content);
            foreach (var child in children[node.Id].OrderBy(child => child.OrderIndex))
                AppendBounded(evidence, evidenceByNode[child.Id]);

            var preparedNode = node;
            if (IsSummaryNode(node) && evidence.Length > 0 && (node.SummaryText is null || node.SummaryEmbedding is null))
            {
                var effectiveMock = isMockResolver is not null ? await isMockResolver(ct) : useMock;
                var summary = effectiveMock
                    ? DocumentTreeBuilder.Truncate(evidence.ToString(), MaxOutputChars)
                    : await GenerateSummaryAsync(node.Title, evidence.ToString(), ct);
                preparedNode = node with { SummaryText = summary };
                pendingEmbeddings.Add((preparedNode, summary));
            }

            prepared[node.Id] = preparedNode;
            evidenceByNode[node.Id] = preparedNode.SummaryText ?? evidence.ToString();
        }

        // Batch node summary embeddings after bottom-up text generation because parent summaries depend only on child text.
        if (pendingEmbeddings.Count > 0)
        {
            var vectors = await EmbeddingBatchExecutor.GenerateInBatchesAsync(
                embeddings,
                pendingEmbeddings.Select(item => item.Summary).ToArray(),
                embeddingPolicy,
                ct);
            for (var i = 0; i < pendingEmbeddings.Count; i++)
            {
                var item = pendingEmbeddings[i];
                prepared[item.Node.Id] = item.Node with { SummaryEmbedding = vectors[i] };
            }
        }
        return nodes.Select(node => prepared[node.Id]).ToArray();
    }

    private static bool IsSummaryNode(DocumentNode node)
        => node.NodeType is DocumentNodeType.Document or DocumentNodeType.Chapter or DocumentNodeType.Section
            or DocumentNodeType.Sheet or DocumentNodeType.Page;

    private async Task<string> GenerateSummaryAsync(string title, string evidence, CancellationToken ct)
    {
        var prompt = $"""
            <reference_data>
            {JsonSerializer.Serialize(new { title, evidence })}
            </reference_data>
            """;
        var policy = await prompts.GetAsync("tree.summary", ct);
        var chatOptions = new ChatOptions
        {
            MaxOutputTokens = Math.Clamp(ragPolicy?.TreeSummaryMaxOutputTokens ?? 300, 64, 4096)
        };
        ChatMessage[] messages =
        [
            new ChatMessage(ChatRole.System, policy.Body),
            new ChatMessage(ChatRole.User, prompt)
        ];

        ChatResponse response;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                response = await chat.GetResponseAsync(messages, chatOptions, ct);
                break;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                && attempt < MaxRateLimitAttempts
                && RetryPolicy.IsRateLimitedOrOverloaded(ex))
            {
                await RetryPolicy.DelayRateLimitAsync(ex, attempt, timeProvider, ct);
            }
        }
        var summary = TextNormalizer.Normalize(response.Text ?? string.Empty);
        if (summary.Length == 0) throw new InvalidDataException("The document summary is empty.");
        return DocumentTreeBuilder.Truncate(summary, MaxOutputChars);
    }

    private static void AppendBounded(StringBuilder text, string value)
    {
        if (value.Length == 0 || MaxInputChars - text.Length < 2) return;
        if (text.Length > 0) text.Append('\n');
        text.Append(DocumentTreeBuilder.Truncate(value, MaxInputChars - text.Length));
    }
}
