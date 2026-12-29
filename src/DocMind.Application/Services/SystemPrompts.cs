using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace DocMind.Application.Services;

public sealed record PromptTemplate(string Body, string? Correction = null)
{
    public const int Contract = 1;
    public static readonly FrozenSet<string> Tasks = new[]
    {
        "chat.answer", "query.rewrite", "retrieval.rerank", "tree.summary", "eval.grounding",
        "studio.summary", "studio.faq", "studio.studyGuide", "studio.mindmap", "studio.audio",
        "ocr.vision", "ocr.vision.text", "ocr.vision.table", "ocr.vision.formula", "ocr.vision.figure",
        "table.plan", "agent.planner", "retrieval.crag_rewrite"
    }.ToFrozenSet(StringComparer.Ordinal);

    public string ValidateAndHash(string task)
    {
        if (!Tasks.Contains(task) || (task == "eval.grounding") != (Correction is not null))
            throw new InvalidDataException("Invalid task or correction.");
        ValidatePart(Body, task == "retrieval.rerank" ? ["{{topK}}"] : []);
        if (Correction is not null) ValidatePart(Correction, ["{{claimCount}}", "{{passageCount}}"]);
        var canonical = FormattableString.Invariant(
            $"{Contract}:{task}:{Encoding.UTF8.GetByteCount(Body)}:{Body}:{Correction}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static void ValidatePart(string value, string[] slots)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 16384 || value.Contains('\0'))
            throw new InvalidDataException("Invalid prompt length or content.");
        foreach (var slot in slots)
        {
            var index = value.IndexOf(slot, StringComparison.Ordinal);
            if (index < 0) throw new InvalidDataException("Missing prompt slot.");
            value = value.Remove(index, slot.Length);
        }
        if (value.Contains('{') || value.Contains('}'))
            throw new InvalidDataException("Unsupported prompt slot.");
    }

    public string Rank(int topK) => Body.Replace("{{topK}}", topK.ToString(CultureInfo.InvariantCulture));

    public string Correct(int claims, int passages) => Body + "\n" + Correction!
        .Replace("{{claimCount}}", claims.ToString(CultureInfo.InvariantCulture))
        .Replace("{{passageCount}}", passages.ToString(CultureInfo.InvariantCulture));
}

public sealed record PromptVersion(string Task, long Version, string Hash, long Revision, PromptTemplate Template)
{
    public bool IsValid()
    {
        try { return Version > 0 && Revision > 0 && Template.ValidateAndHash(Task) == Hash; }
        catch (InvalidDataException) { return false; }
    }
}

public interface IPromptSource
{
    Task<FrozenDictionary<string, PromptVersion>> ReadAsync(CancellationToken ct);
}

public sealed class PromptUnavailableException() : Exception("System prompt unavailable.");

public sealed class PromptSession(
    IPromptSource source,
    ILogger<PromptSession> logger,
    string provider,
    string model,
    Func<CancellationToken, ValueTask<(string Provider, string Model)>>? modelResolver = null)
{
    private readonly object sync = new();
    private Task<FrozenDictionary<string, PromptVersion>>? pinned;

    public async Task<PromptTemplate> GetAsync(string task, CancellationToken ct)
        => (await PinAsync(task, ct)).Template;

    public async Task<PromptVersion> PinAsync(string task, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Task<FrozenDictionary<string, PromptVersion>> snapshot;
        lock (sync)
        {
            if (pinned is null || pinned.IsFaulted || pinned.IsCanceled
                || (pinned.IsCompletedSuccessfully && pinned.Result.Count == 0))
            {
                pinned = source.ReadAsync(CancellationToken.None);
            }
            snapshot = pinned;
        }
        var versions = await snapshot.WaitAsync(ct);
        var activeProvider = provider;
        var activeModel = model;
        if (modelResolver is not null)
        {
            (activeProvider, activeModel) = await modelResolver(ct);
        }

        if (!versions.TryGetValue(task, out var entry) || entry.Task != task || !entry.IsValid())
        {
            logger.LogWarning("Prompt unavailable for {Task} on {Provider} {Model}", task, activeProvider, activeModel);
            throw new PromptUnavailableException();
        }

        Activity.Current?.AddEvent(new ActivityEvent("prompt.selected", tags: new ActivityTagsCollection
        {
            ["prompt.task"] = task, ["prompt.version"] = entry.Version, ["prompt.hash"] = entry.Hash,
            ["prompt.revision"] = entry.Revision, ["ai.provider"] = activeProvider, ["ai.model"] = activeModel
        }));
        logger.LogInformation("Prompt {Task} version {Version} hash {Hash} revision {Revision} on {Provider} {Model}",
            task, entry.Version, entry.Hash, entry.Revision, activeProvider, activeModel);
        return entry;
    }
}
