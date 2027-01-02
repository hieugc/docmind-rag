using System.Text.Json;
using System.Text.RegularExpressions;
using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.Extensions.AI;

namespace DocMind.Application.Services;

public sealed class StudioAudioCache
{
    private const long MaxTotalBytes = 50L * 1024 * 1024;
    private static readonly TimeSpan SlidingExpiration = TimeSpan.FromMinutes(30);

    private readonly object _lock = new();
    private readonly Dictionary<(Guid TenantId, string OwnerUserId, Guid AudioId), LinkedListNode<CacheItem>> _map = new();
    private readonly LinkedList<CacheItem> _lru = new();
    private long _currentBytes;

    public void Set(Guid tenantId, Guid id, byte[] bytes) => Set(tenantId, AccessOwnership.SystemOwner, id, bytes, null);

    public void Set(Guid tenantId, Guid id, byte[] bytes, Guid? notebookId)
        => Set(tenantId, AccessOwnership.SystemOwner, id, bytes, notebookId);

    public void Set(Guid tenantId, string ownerUserId, Guid id, byte[] bytes, Guid? notebookId = null)
    {
        if (bytes.Length > MaxTotalBytes) return;

        var key = (tenantId, AccessOwnership.NormalizeOwner(ownerUserId), id);
        var now = DateTimeOffset.UtcNow;

        lock (_lock)
        {
            EvictExpired(now);

            if (_map.TryGetValue(key, out var existing))
            {
                _currentBytes -= existing.Value.Bytes.Length;
                _lru.Remove(existing);
                _map.Remove(key);
            }

            while (_currentBytes + bytes.Length > MaxTotalBytes && _lru.Last is not null)
            {
                var tail = _lru.Last;
                _currentBytes -= tail.Value.Bytes.Length;
                _map.Remove(tail.Value.Key);
                _lru.RemoveLast();
            }

            var node = new LinkedListNode<CacheItem>(new CacheItem(key, notebookId, bytes, now + SlidingExpiration));
            _lru.AddFirst(node);
            _map[key] = node;
            _currentBytes += bytes.Length;
        }
    }

    public int EvictOwner(Guid tenantId, string ownerUserId)
    {
        var owner = AccessOwnership.NormalizeOwner(ownerUserId);
        var removed = 0;
        lock (_lock)
        {
            var node = _lru.First;
            while (node is not null)
            {
                var next = node.Next;
                if (node.Value.Key.TenantId == tenantId && node.Value.Key.OwnerUserId == owner)
                {
                    _currentBytes -= node.Value.Bytes.Length;
                    _map.Remove(node.Value.Key);
                    _lru.Remove(node);
                    removed++;
                }
                node = next;
            }
        }
        return removed;
    }

    public int EvictNotebook(Guid tenantId, Guid notebookId)
    {
        var removed = 0;
        lock (_lock)
        {
            var node = _lru.First;
            while (node is not null)
            {
                var next = node.Next;
                if (node.Value.Key.TenantId == tenantId && node.Value.NotebookId == notebookId)
                {
                    _currentBytes -= node.Value.Bytes.Length;
                    _map.Remove(node.Value.Key);
                    _lru.Remove(node);
                    removed++;
                }
                node = next;
            }
        }
        return removed;
    }

    public int EvictTenant(Guid tenantId)
    {
        var removed = 0;
        lock (_lock)
        {
            var node = _lru.First;
            while (node is not null)
            {
                var next = node.Next;
                if (node.Value.Key.TenantId == tenantId)
                {
                    _currentBytes -= node.Value.Bytes.Length;
                    _map.Remove(node.Value.Key);
                    _lru.Remove(node);
                    removed++;
                }
                node = next;
            }
        }
        return removed;
    }

    public byte[]? Get(Guid tenantId, Guid id)
        => Get(tenantId, AccessOwnership.SystemOwner, id);

    public byte[]? Get(Guid tenantId, string ownerUserId, Guid id)
    {
        var key = (tenantId, AccessOwnership.NormalizeOwner(ownerUserId), id);
        var now = DateTimeOffset.UtcNow;

        lock (_lock)
        {
            if (!_map.TryGetValue(key, out var node))
                return null;

            if (node.Value.ExpiresAtUtc <= now)
            {
                _currentBytes -= node.Value.Bytes.Length;
                _map.Remove(key);
                _lru.Remove(node);
                return null;
            }

            node.Value.ExpiresAtUtc = now + SlidingExpiration;
            _lru.Remove(node);
            _lru.AddFirst(node);
            return node.Value.Bytes;
        }
    }

    private void EvictExpired(DateTimeOffset now)
    {
        while (_lru.Last is not null && _lru.Last.Value.ExpiresAtUtc <= now)
        {
            var tail = _lru.Last;
            _currentBytes -= tail.Value.Bytes.Length;
            _map.Remove(tail.Value.Key);
            _lru.RemoveLast();
        }
    }

    private sealed class CacheItem((Guid TenantId, string OwnerUserId, Guid AudioId) key, Guid? notebookId, byte[] bytes, DateTimeOffset expiresAtUtc)
    {
        public (Guid TenantId, string OwnerUserId, Guid AudioId) Key { get; } = key;
        public Guid? NotebookId { get; } = notebookId;
        public byte[] Bytes { get; } = bytes;
        public DateTimeOffset ExpiresAtUtc { get; set; } = expiresAtUtc;
    }
}

public sealed partial class StudioService(
    IChatClient chatClient,
    IDocumentStore store,
    IAudioSpeechSynthesizer audioSynthesizer,
    StudioAudioCache audioCache,
    ITenantContext tenantContext,
    PromptSession prompts,
    IObjectStorage? objectStorage = null,
    ITenantPolicyStore? tenantPolicyStore = null)
{

    public async Task<StudioArtifact> GenerateArtifactAsync(
        Guid notebookId,
        StudioGenerateRequest request,
        CancellationToken ct = default)
    {
        var chunks = await store.GetChunksByNotebookAsync(notebookId, request.DocumentIds, limit: 20, ct, request.SelectedNodeIds);
        if (chunks.Count == 0)
        {
            throw new InvalidOperationException("No selected source chunks found in this notebook.");
        }

        var (title, task) = request.Type switch
        {
            StudioArtifactType.Summary => ("Briefing Doc & Summary", "studio.summary"),
            StudioArtifactType.Faq => ("Frequently Asked Questions", "studio.faq"),
            StudioArtifactType.StudyGuide => ("Study Guide & Key Concepts", "studio.studyGuide"),
            StudioArtifactType.Mindmap => ("Knowledge Mindmap", "studio.mindmap"),
            _ => throw new ArgumentOutOfRangeException(nameof(request.Type))
        };
        var prompt = await prompts.GetAsync(task, ct);
        var subordinatePrompt = await ResolveSubordinatePromptAsync(notebookId, ct);
        var response = await chatClient.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System, prompt.Body),
                BuildSourceContext(chunks, subordinatePrompt),
                new ChatMessage(ChatRole.User, $"Generate {title} from the selected sources.")
            ],
            cancellationToken: ct);

        var content = response.Text;
        if (request.Type == StudioArtifactType.Mindmap && (content is null || !Regex.IsMatch(content, @"(?m)^\s*mindmap\s*$")))
        {
            var topics = chunks.Select(chunk => chunk.SectionTitle ?? "Source")
                .Select(title => Regex.Replace(title, @"[^\p{L}\p{N} ]", " ").Trim())
                .Where(title => title.Length > 0)
                .Distinct().Take(8);
            content = "mindmap\n  root(Notebook)\n" + string.Join("\n", topics.Select(topic => $"    {topic}"));
        }
        else if (string.IsNullOrWhiteSpace(content))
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
        AudioOverviewRequest request,
        CancellationToken ct = default)
    {
        var chunks = await store.GetChunksByNotebookAsync(notebookId, request.DocumentIds, limit: 16, ct, request.SelectedNodeIds);
        if (chunks.Count == 0)
        {
            throw new InvalidOperationException("No selected source chunks found in this notebook.");
        }

        var prompt = await prompts.GetAsync("studio.audio", ct);
        var subordinatePrompt = await ResolveSubordinatePromptAsync(notebookId, ct);
        var response = await chatClient.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System, prompt.Body),
                BuildSourceContext(chunks, subordinatePrompt),
                new ChatMessage(ChatRole.User, "Write the 2-host Audio Overview script.")
            ],
            cancellationToken: ct);

        var script = ParseDialogueScript(response.Text, chunks);
        var id = Guid.NewGuid();
        string? audioUrl = null;
        var mode = "WebSpeech";
        string? fallbackReason = null;

        var outcome = await audioSynthesizer.SynthesizeWithFallbackAsync(script, ct);
        if (outcome.Clips is { } clips && clips.Count == script.Count && clips.All(clip => clip.Length > 0))
        {
            using var combined = new MemoryStream();
            var withAudio = new AudioDialogueTurn[script.Count];
            for (var index = 0; index < script.Count; index++)
            {
                var clipId = Guid.NewGuid();
                await StoreAudioBytesAsync(notebookId, clipId, clips[index], ct);
                withAudio[index] = script[index] with { AudioUrl = $"/api/notebooks/{notebookId}/audio/{clipId}.mp3" };
                await combined.WriteAsync(clips[index], ct);
            }
            await StoreAudioBytesAsync(notebookId, id, combined.ToArray(), ct);
            script = withAudio;
            audioUrl = $"/api/notebooks/{notebookId}/audio/{id}.mp3";
            mode = "OpenAITts";
        }
        else
        {
            fallbackReason = outcome.FallbackReason ?? "OpenAI TTS unavailable — switched cleanly to browser Web Speech.";
        }

        return new AudioOverviewResult(
            Id: id,
            NotebookId: notebookId,
            Title: "Audio Overview — 2-Host Deep Dive",
            Mode: mode,
            AudioUrl: audioUrl,
            Script: script,
            CreatedAtUtc: DateTimeOffset.UtcNow,
            FallbackReason: fallbackReason);
    }

    public byte[]? GetAudioBytes(Guid audioId)
        => audioCache.Get(tenantContext.TenantId, tenantContext.GetOwnerUserId(), audioId);

    public async Task<byte[]?> GetAudioBytesAsync(Guid audioId, CancellationToken ct = default)
    {
        var owner = tenantContext.GetOwnerUserId();
        if (audioCache.Get(tenantContext.TenantId, owner, audioId) is { } cached)
            return cached;
        if (objectStorage is null) return null;

        await using var stored = await objectStorage.OpenReadAsync(DocumentObjectKeys.LegacyAudio(tenantContext.TenantId, audioId), ct: ct);
        if (stored is null) return null;
        await using var ms = new MemoryStream();
        await stored.Stream.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();
        audioCache.Set(tenantContext.TenantId, owner, audioId, bytes);
        return bytes;
    }

    public async Task<byte[]?> GetAudioBytesAsync(Guid notebookId, Guid audioId, CancellationToken ct = default)
    {
        var owner = tenantContext.GetOwnerUserId();
        if (audioCache.Get(tenantContext.TenantId, owner, audioId) is { } cached)
            return cached;
        // Verify caller can access the parent notebook before reading persisted audio objects.
        if (await store.GetNotebookAsync(notebookId, ct) is null)
            return null;
        if (objectStorage is null) return null;

        await using var stored = await objectStorage.OpenReadAsync(
                DocumentObjectKeys.NotebookAudio(tenantContext.TenantId, notebookId, audioId), ct: ct)
            ?? await objectStorage.OpenReadAsync(
                DocumentObjectKeys.LegacyAudio(tenantContext.TenantId, audioId), ct: ct);
        if (stored is null) return null;
        await using var ms = new MemoryStream();
        await stored.Stream.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();
        audioCache.Set(tenantContext.TenantId, owner, audioId, bytes, notebookId);
        return bytes;
    }

    private async Task StoreAudioBytesAsync(Guid notebookId, Guid audioId, byte[] bytes, CancellationToken ct)
    {
        audioCache.Set(tenantContext.TenantId, tenantContext.GetOwnerUserId(), audioId, bytes, notebookId);
        if (objectStorage is null) return;
        await using var ms = new MemoryStream(bytes, writable: false);
        await objectStorage.PutAsync(DocumentObjectKeys.NotebookAudio(tenantContext.TenantId, notebookId, audioId), ms, "audio/mpeg", ct: ct);
    }

    private async Task<string?> ResolveSubordinatePromptAsync(Guid notebookId, CancellationToken ct)
    {
        var notebook = await store.GetNotebookAsync(notebookId, ct);
        var tenant = tenantPolicyStore is not null ? await tenantPolicyStore.GetTenantAsync(tenantContext.TenantId, ct) : null;
        var (resolved, _) = PromptComposer.ResolveSubordinatePrompt(
            notebook?.AgentPrompt, notebook?.AgentPromptHash, tenant?.DefaultAgentPrompt, spansMultipleNotebooks: false);
        return resolved;
    }

    private static ChatMessage BuildSourceContext(IReadOnlyList<DocumentChunk> chunks, string? subordinateAgentPrompt = null)
    {
        var passages = chunks.Select((chunk, index) => new
        {
            index = index + 1,
            chunk.SectionTitle,
            chunk.Content
        });
        var data = JsonSerializer.Serialize(passages, JsonSerializerOptions.Web);
        var subordinateMsg = PromptComposer.FormatSubordinateUserMessage(subordinateAgentPrompt);
        var body = subordinateMsg is null
            ? $"<reference_data>\n{data}\n</reference_data>"
            : $"<reference_data>\n{data}\n</reference_data>\n\n{subordinateMsg}";
        return new ChatMessage(ChatRole.User, body);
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

        if (turns.Count >= 2) return turns.Take(12).ToArray();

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
