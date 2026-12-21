using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using DocMind.Application.Abstractions;
using DocMind.Domain.Models;
using Microsoft.Extensions.AI;

namespace DocMind.Application.Services;

public sealed class RagChatService(
    IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
    IChatClient chatClient,
    IDocumentStore store)
{
    public async IAsyncEnumerable<ChatStreamEvent> StreamAnswerAsync(
        ChatRequest request,
        string providerName,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Query))
        {
            yield return new ChatStreamEvent("error", Error: "Query cannot be empty.");
            yield break;
        }

        var embedSw = Stopwatch.StartNew();
        var queryEmbedding = await embeddingGenerator.GenerateVectorAsync(request.Query, cancellationToken: ct);
        embedSw.Stop();

        var retrievalSw = Stopwatch.StartNew();
        var hits = await store.HybridSearchAsync(
            request.Query,
            queryEmbedding.ToArray(),
            Math.Clamp(request.TopK, 1, 15),
            request.DocumentIdFilter,
            request.NotebookId,
            request.DocumentIds,
            ct);
        retrievalSw.Stop();

        var citations = BuildCitations(hits);
        yield return new ChatStreamEvent(
            "citations",
            Citations: citations,
            Metrics: new RetrievalMetrics(
                RetrievalMs: retrievalSw.ElapsedMilliseconds,
                EmbeddingMs: embedSw.ElapsedMilliseconds,
                CandidateCount: hits.Count,
                Provider: providerName));

        var messages = BuildMessages(request, hits);

        await foreach (var update in chatClient.GetStreamingResponseAsync(messages, cancellationToken: ct))
        {
            if (!string.IsNullOrEmpty(update.Text))
            {
                yield return new ChatStreamEvent("token", Delta: update.Text);
            }
        }

        yield return new ChatStreamEvent("done");
    }

    public static IReadOnlyList<Citation> BuildCitations(IReadOnlyList<RetrievalResult> hits)
    {
        return hits
            .Select((h, idx) => new Citation(
                Index: idx + 1,
                ChunkId: h.ChunkId,
                DocumentId: h.DocumentId,
                FileName: h.FileName,
                PageNumber: h.PageNumber,
                SectionTitle: h.SectionTitle,
                Snippet: h.Content.Length > 280 ? h.Content[..280] + "..." : h.Content,
                Score: h.RrfScore))
            .ToList();
    }

    private static List<ChatMessage> BuildMessages(
        ChatRequest request,
        IReadOnlyList<RetrievalResult> hits)
    {
        var contextBuilder = new StringBuilder();
        if (hits.Count == 0)
        {
            contextBuilder.AppendLine("No relevant document chunks were found in the selected sources.");
        }
        else
        {
            for (var i = 0; i < hits.Count; i++)
            {
                var hit = hits[i];
                var meta = new StringBuilder($"[{i + 1}] Source: {hit.FileName}");
                if (hit.PageNumber.HasValue) meta.Append($" | Page {hit.PageNumber}");
                if (!string.IsNullOrWhiteSpace(hit.SectionTitle)) meta.Append($" | Section: {hit.SectionTitle}");
                contextBuilder.AppendLine(meta.ToString());
                contextBuilder.AppendLine(hit.Content);
                contextBuilder.AppendLine();
            }
        }

        var systemPrompt = $"""
            You are DocMind, an enterprise knowledge base assistant.
            Answer the user's question strictly using the provided context chunks below.
            Always cite your sources inline using bracketed numbers like [1], [2] matching the chunk numbers.
            If the context does not contain enough information to answer, clearly state what is missing instead of guessing.

            Context:
            {contextBuilder}
            """;

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, systemPrompt)
        };

        if (request.History is { Count: > 0 })
        {
            foreach (var turn in request.History.TakeLast(6))
            {
                var role = turn.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase)
                    ? ChatRole.Assistant
                    : ChatRole.User;
                messages.Add(new ChatMessage(role, turn.Content));
            }
        }

        messages.Add(new ChatMessage(ChatRole.User, request.Query));
        return messages;
    }
}
