using System.Text;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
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
    TimeProvider? timeProvider = null,
    TimeSpan? callTimeout = null,
    int maxSiblingConcurrency = 2)
{
    private readonly TimeSpan _callTimeout = callTimeout ?? TimeSpan.FromSeconds(30);
    private readonly int _maxSiblingConcurrency = Math.Clamp(maxSiblingConcurrency, 1, 4);
    private const int MaxInputChars = 6000;
    private const int MaxOutputChars = 1000;
    private const int MaxRateLimitAttempts = 6;
    private static readonly string[] AllowedCategories =
    [
        "Legal/Compliance",
        "Finance/Accounting",
        "Technical/Hardware",
        "Research/Academic",
        "Operations/Invoice",
        "Forms/Tax",
        "General"
    ];

    public Task<IReadOnlyList<DocumentNode>> SummarizeAsync(
        IReadOnlyList<DocumentNode> nodes,
        IReadOnlyList<DocumentChunk> chunks,
        CancellationToken ct = default,
        IEmbeddingGenerator<string, Embedding<float>>? embeddingOverride = null,
        EmbeddingPolicy? policyOverride = null)
        => SummarizeCoreAsync(nodes, chunks, rootOnly: false, embeddingOverride, policyOverride, ct);

    public Task<IReadOnlyList<DocumentNode>> SummarizeRootOnlyAsync(
        IReadOnlyList<DocumentNode> nodes,
        IReadOnlyList<DocumentChunk> chunks,
        CancellationToken ct = default,
        IEmbeddingGenerator<string, Embedding<float>>? embeddingOverride = null,
        EmbeddingPolicy? policyOverride = null)
        => SummarizeCoreAsync(nodes, chunks, rootOnly: true, embeddingOverride, policyOverride, ct);

    private async Task<IReadOnlyList<DocumentNode>> SummarizeCoreAsync(
        IReadOnlyList<DocumentNode> nodes,
        IReadOnlyList<DocumentChunk> chunks,
        bool rootOnly,
        IEmbeddingGenerator<string, Embedding<float>>? embeddingOverride,
        EmbeddingPolicy? policyOverride,
        CancellationToken ct)
    {
        var children = nodes.ToLookup(node => node.ParentId);
        var directEvidence = chunks.ToLookup(chunk => chunk.NodeId);
        var prepared = new Dictionary<Guid, DocumentNode>();
        var evidenceByNode = new Dictionary<Guid, string>();
        var pendingEmbeddings = new List<(DocumentNode Node, string EmbedText)>();

        foreach (var depthGroup in nodes
            .GroupBy(node => node.Depth)
            .OrderByDescending(group => group.Key))
        {
            ct.ThrowIfCancellationRequested();
            var levelNodes = depthGroup.OrderBy(node => node.OrderIndex).ToArray();
            var levelEvidence = new string[levelNodes.Length];
            var levelResults = new (DocumentNode Node, string? EmbedText)[levelNodes.Length];
            var toSummarize = new List<int>(levelNodes.Length);

            for (var i = 0; i < levelNodes.Length; i++)
            {
                var node = levelNodes[i];
                var evidence = CollectEvidence(directEvidence[node.Id], children[node.Id], evidenceByNode);
                levelEvidence[i] = evidence;
                var isRoot = node.NodeType == DocumentNodeType.Document;
                if ((!rootOnly || isRoot) && IsSummaryNode(node) && evidence.Length > 0
                    && (node.SummaryText is null || node.SummaryEmbedding is null))
                {
                    toSummarize.Add(i);
                }
                else
                {
                    levelResults[i] = (node, null);
                }
            }

            // Same-depth siblings are independent and write into disjoint array slots for deterministic ordering.
            if (toSummarize.Count == 1)
            {
                var idx = toSummarize[0];
                var node = levelNodes[idx];
                var summary = await PrepareSummaryAsync(node, levelEvidence[idx], node.NodeType == DocumentNodeType.Document, ct);
                levelResults[idx] = (summary.Node, summary.EmbedText);
            }
            else if (toSummarize.Count > 1)
            {
                await Parallel.ForEachAsync(
                    toSummarize,
                    new ParallelOptions { MaxDegreeOfParallelism = _maxSiblingConcurrency, CancellationToken = ct },
                    async (idx, token) =>
                    {
                        var node = levelNodes[idx];
                        var summary = await PrepareSummaryAsync(node, levelEvidence[idx], node.NodeType == DocumentNodeType.Document, token);
                        levelResults[idx] = (summary.Node, summary.EmbedText);
                    });
            }

            for (var i = 0; i < levelNodes.Length; i++)
            {
                var (preparedNode, embedText) = levelResults[i];
                prepared[preparedNode.Id] = preparedNode;
                evidenceByNode[preparedNode.Id] = preparedNode.SummaryText ?? levelEvidence[i];
                if (embedText is not null)
                    pendingEmbeddings.Add((preparedNode, embedText));
            }
        }

        // Parent summaries depend on child text only, so all vectors can be generated after the traversal.
        if (pendingEmbeddings.Count > 0)
            await AttachEmbeddingsAsync(pendingEmbeddings, prepared, embeddingOverride ?? embeddings,
                policyOverride ?? embeddingPolicy, ct);
        return nodes.Select(node => prepared[node.Id]).ToArray();
    }

    private static string CollectEvidence(
        IEnumerable<DocumentChunk> directEvidence, IEnumerable<DocumentNode> children,
        IReadOnlyDictionary<Guid, string> evidenceByNode)
    {
        var evidence = new StringBuilder();
        foreach (var chunk in directEvidence.OrderBy(chunk => chunk.ChunkIndex))
            AppendBounded(evidence, chunk.Content);
        foreach (var child in children.OrderBy(child => child.OrderIndex))
            AppendBounded(evidence, evidenceByNode[child.Id]);
        return evidence.ToString();
    }

    private async Task<(DocumentNode Node, string EmbedText)> PrepareSummaryAsync(
        DocumentNode node, string evidence, bool isRoot, CancellationToken ct)
    {
        var effectiveMock = isMockResolver is not null ? await isMockResolver(ct) : useMock;
        string summary;
        string? category = null;
        string[]? tags = null;
        if (effectiveMock)
        {
            summary = DocumentTreeBuilder.Truncate(TextNormalizer.Normalize(evidence), MaxOutputChars);
        }
        else
        {
            var raw = await GenerateSummaryAsync(node.Title, evidence, isRoot, ct);
            if (TryExtractRootMetadata(raw, out var parsedSummary, out var parsedCategory, out var parsedTags))
            {
                summary = parsedSummary;
                if (isRoot)
                {
                    category = parsedCategory;
                    tags = parsedTags;
                }
            }
            else
            {
                summary = DocumentTreeBuilder.Truncate(raw, MaxOutputChars);
            }
        }

        var updatedSourceMetaJson = node.SourceMetaJson;
        if (isRoot && (category is not null || tags is { Length: > 0 }))
        {
            var existingMeta = DocumentSourceMeta.Deserialize(node.SourceMetaJson) ?? new DocumentSourceMeta();
            updatedSourceMetaJson = DocumentSourceMeta.Serialize(existingMeta with
            {
                Category = category ?? existingMeta.Category,
                Tags = tags is { Length: > 0 } ? tags : existingMeta.Tags
            });
        }

        var preparedNode = node with { SummaryText = summary, SourceMetaJson = updatedSourceMetaJson };
        var embedText = isRoot ? BuildSummaryEmbeddingText(summary, category, tags) : summary;
        return (preparedNode, embedText);
    }

    private static async Task AttachEmbeddingsAsync(
        IReadOnlyList<(DocumentNode Node, string EmbedText)> pending,
        IDictionary<Guid, DocumentNode> prepared,
        IEmbeddingGenerator<string, Embedding<float>> generator, EmbeddingPolicy? policy, CancellationToken ct)
    {
        var vectors = await EmbeddingBatchExecutor.GenerateInBatchesAsync(
            generator, pending.Select(item => item.EmbedText).ToArray(), policy, ct);
        for (var i = 0; i < pending.Count; i++)
        {
            var node = pending[i].Node;
            prepared[node.Id] = node with { SummaryEmbedding = vectors[i] };
        }
    }

    internal static bool IsSummaryNode(DocumentNode node)
        => (node.NodeType is DocumentNodeType.Document or DocumentNodeType.Chapter or DocumentNodeType.Sheet or DocumentNodeType.Page)
           || (node.NodeType == DocumentNodeType.Section && !node.Title.Equals("ocr", StringComparison.OrdinalIgnoreCase));

    internal static bool IsDeferredSummaryNode(DocumentNode node)
        => node.NodeType != DocumentNodeType.Document && IsSummaryNode(node);

    public static string BuildSummaryEmbeddingText(string summary, string? category, IReadOnlyList<string>? tags)
    {
        if (string.IsNullOrWhiteSpace(category) && tags is not { Count: > 0 })
            return summary;
        var header = string.Join(" | ", new[]
        {
            string.IsNullOrWhiteSpace(category) ? null : category,
            tags is { Count: > 0 } ? string.Join(", ", tags) : null
        }.Where(part => part is not null));
        return DocumentTreeBuilder.Truncate($"{header}: {summary}", MaxOutputChars);
    }

    internal static bool TryExtractRootMetadata(
        string raw,
        out string summary,
        out string? category,
        out string[]? tags)
    {
        summary = "";
        category = null;
        tags = null;
        if (LlmJsonExtractor.TryExtractObject(raw) is not { } json)
            return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("summary", out var summaryEl)
                || summaryEl.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var parsedSummary = TextNormalizer.Normalize(summaryEl.GetString() ?? string.Empty);
            if (string.IsNullOrWhiteSpace(parsedSummary))
                return false;

            if (root.TryGetProperty("category", out var categoryEl) && categoryEl.ValueKind == JsonValueKind.String)
                category = NormalizeCategory(categoryEl.GetString());

            if (root.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
            {
                tags = tagsEl.EnumerateArray()
                    .Where(el => el.ValueKind == JsonValueKind.String)
                    .Select(el => TextNormalizer.Normalize(el.GetString() ?? string.Empty))
                    .Where(tag => !string.IsNullOrWhiteSpace(tag))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(5)
                    .ToArray();
                if (tags.Length == 0) tags = null;
            }

            summary = DocumentTreeBuilder.Truncate(parsedSummary, MaxOutputChars);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? NormalizeCategory(string? raw)
    {
        var normalized = TextNormalizer.Normalize(raw ?? string.Empty);
        if (string.IsNullOrWhiteSpace(normalized)) return null;
        return AllowedCategories.FirstOrDefault(c => c.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            ?? AllowedCategories.FirstOrDefault(c => normalized.Contains(c.Split('/')[0], StringComparison.OrdinalIgnoreCase))
            ?? "General";
    }

    private async Task<string> GenerateSummaryAsync(string title, string evidence, bool isRoot, CancellationToken ct)
    {
        var policy = await prompts.GetAsync("tree.summary", ct);
        var userContent = isRoot
            ? $"""
                <reference_data>
                {JsonSerializer.Serialize(new { title, evidence })}
                </reference_data>
                Return a JSON object with fields: summary (string), category (one of: "Legal/Compliance", "Finance/Accounting", "Technical/Hardware", "Research/Academic", "Operations/Invoice", "Forms/Tax", "General"), and tags (array of up to 5 short lowercase topic tags).
                """
            : $"""
                <reference_data>
                {JsonSerializer.Serialize(new { title, evidence })}
                </reference_data>
                """;
        var maxTokens = ragPolicy?.TreeSummaryMaxOutputTokens ?? 300;
        if (isRoot && maxTokens < 800) maxTokens = 800;
        var chatOptions = new ChatOptions
        {
            MaxOutputTokens = Math.Clamp(maxTokens, 64, 4096),
            ResponseFormat = isRoot ? ChatResponseFormat.Json : null
        };
        ChatMessage[] messages =
        [
            new ChatMessage(ChatRole.System, policy.Body),
            new ChatMessage(ChatRole.User, userContent)
        ];

        ChatResponse response;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var callTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                callTimeout.CancelAfter(_callTimeout);
                response = await chat.GetResponseAsync(messages, chatOptions, callTimeout.Token);
                break;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("The document summary request timed out after 30 seconds.");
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
        return summary;
    }

    private static void AppendBounded(StringBuilder text, string value)
    {
        if (value.Length == 0 || MaxInputChars - text.Length < 2) return;
        if (text.Length > 0) text.Append('\n');
        text.Append(DocumentTreeBuilder.Truncate(value, MaxInputChars - text.Length));
    }
}
