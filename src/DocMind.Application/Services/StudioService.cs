using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.Extensions.AI;

namespace DocMind.Application.Services;

public sealed class StudioAudioCache
{
    private readonly ConcurrentDictionary<(Guid TenantId, Guid AudioId), byte[]> _audioCache = new();
    public void Set(Guid tenantId, Guid id, byte[] bytes) => _audioCache[(tenantId, id)] = bytes;
    public byte[]? Get(Guid tenantId, Guid id) => _audioCache.GetValueOrDefault((tenantId, id));
}

public sealed partial class StudioService(
    IChatClient chatClient,
    IDocumentStore store,
    IAudioSpeechSynthesizer audioSynthesizer,
    StudioAudioCache audioCache,
    ITenantContext tenantContext)
{

    public async Task<StudioArtifact> GenerateArtifactAsync(
        Guid notebookId,
        StudioGenerateRequest request,
        CancellationToken ct = default)
    {
        var chunks = await store.GetChunksByNotebookAsync(notebookId, request.DocumentIds, limit: 20, ct);
        if (chunks.Count == 0)
        {
            throw new InvalidOperationException("No selected source chunks found in this notebook.");
        }

        var context = BuildSourceContext(chunks);
        var (title, instruction) = request.Type switch
        {
            StudioArtifactType.Summary => ("Briefing Doc & Summary",
                "Write a crisp executive briefing document with Key Takeaways, Core Themes, and Actionable Insights."),
            StudioArtifactType.Faq => ("Frequently Asked Questions",
                "Generate 5-7 high-value Q&A pairs grounded strictly in the provided sources."),
            StudioArtifactType.StudyGuide => ("Study Guide & Key Concepts",
                "Create a structured study guide with Core Concepts, Definitions, and Review Questions."),
            StudioArtifactType.Mindmap => ("Knowledge Mindmap",
                "Output a Mermaid mindmap diagram (`mindmap` syntax) summarizing the hierarchy of topics in the sources."),
            _ => throw new ArgumentOutOfRangeException(nameof(request.Type))
        };

        var prompt = $"""
            {instruction}
            Ground every statement strictly in the context below.

            [1] Source: Notebook Sources
            {context}
            """;

        var response = await chatClient.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System, prompt),
                new ChatMessage(ChatRole.User, $"Generate {title} from the selected sources.")
            ],
            cancellationToken: ct);

        var content = response.Text;
        if (string.IsNullOrWhiteSpace(content))
        {
            content = $"## {title}\n\n{chunks[0].Content}";
        }

        var artifact = new StudioArtifact
        {
            NotebookId = notebookId,
            Type = request.Type,
            Title = title,
            Content = content
        };

        await store.SaveArtifactAsync(artifact, ct);
        return artifact;
    }

    public async Task<AudioOverviewResult> GenerateAudioOverviewAsync(
        Guid notebookId,
        IReadOnlyList<Guid>? documentIds,
        CancellationToken ct = default)
    {
        var chunks = await store.GetChunksByNotebookAsync(notebookId, documentIds, limit: 16, ct);
        if (chunks.Count == 0)
        {
            throw new InvalidOperationException("No selected source chunks found in this notebook.");
        }

        var context = BuildSourceContext(chunks);
        var systemPrompt = $"""
            You are a podcast script writer. Create a concise, engaging 6-turn conversation between two hosts:
            Alex (curious analyst) and Maya (domain expert), discussing the key insights from the sources below.
            Format every line strictly as:
            Alex: <spoken line>
            Maya: <spoken line>

            [1] Source: Notebook Sources
            {context}
            """;

        var response = await chatClient.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System, systemPrompt),
                new ChatMessage(ChatRole.User, "Write the 2-host Audio Overview script.")
            ],
            cancellationToken: ct);

        var script = ParseDialogueScript(response.Text, chunks);
        var id = Guid.NewGuid();
        string? audioUrl = null;
        var mode = "WebSpeech";

        if (audioSynthesizer.IsEnabled)
        {
            var mp3 = await audioSynthesizer.SynthesizeDialogueAsync(script, ct);
            if (mp3 is { Length: > 0 })
            {
                audioCache.Set(tenantContext.TenantId, id, mp3);
                audioUrl = $"/api/audio/{id}.mp3";
                mode = "OpenAITts";
            }
        }

        return new AudioOverviewResult(
            Id: id,
            NotebookId: notebookId,
            Title: "Audio Overview — 2-Host Deep Dive",
            Mode: mode,
            AudioUrl: audioUrl,
            Script: script,
            CreatedAtUtc: DateTimeOffset.UtcNow);
    }

    public byte[]? GetAudioBytes(Guid audioId)
        => audioCache.Get(tenantContext.TenantId, audioId);

    private static string BuildSourceContext(IReadOnlyList<DocumentChunk> chunks)
    {
        var sb = new StringBuilder();
        foreach (var c in chunks)
        {
            if (!string.IsNullOrWhiteSpace(c.SectionTitle))
                sb.AppendLine($"### {c.SectionTitle}");
            sb.AppendLine(c.Content);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    internal static IReadOnlyList<AudioDialogueTurn> ParseDialogueScript(
        string? rawText,
        IReadOnlyList<DocumentChunk> fallbackChunks)
    {
        var turns = new List<AudioDialogueTurn>();
        if (!string.IsNullOrWhiteSpace(rawText))
        {
            foreach (var line in rawText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var match = SpeakerLineRegex().Match(line);
                if (match.Success)
                {
                    turns.Add(new AudioDialogueTurn(match.Groups[1].Value.Trim(), match.Groups[2].Value.Trim()));
                }
            }
        }

        if (turns.Count >= 2) return turns;

        // Deterministic 2-host fallback when running with MockChatClient or non-formatted output.
        var snippet1 = fallbackChunks[0].Content;
        if (snippet1.Length > 220) snippet1 = snippet1[..220] + "...";
        var snippet2 = fallbackChunks.Count > 1 ? fallbackChunks[1].Content : fallbackChunks[0].Content;
        if (snippet2.Length > 220) snippet2 = snippet2[..220] + "...";

        return
        [
            new AudioDialogueTurn("Alex", "Welcome to DocMind Audio Overview. Today we are unpacking the key takeaways from your selected notebook sources."),
            new AudioDialogueTurn("Maya", $"Thanks Alex! The first major highlight from the documents is: {snippet1}"),
            new AudioDialogueTurn("Alex", "That sets a clear foundation. What else stands out when we look deeper into the material?"),
            new AudioDialogueTurn("Maya", $"Another critical detail covered in the sources is: {snippet2}")
        ];
    }

    [GeneratedRegex(@"^(Alex|Maya|Host A|Host B)\s*:\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SpeakerLineRegex();
}
