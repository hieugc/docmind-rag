using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocMind.Application.Services;
using DocMind.Domain.Models;
using Microsoft.Extensions.Logging;

namespace DocMind.Infrastructure.AI;

public sealed partial class HttpCrossEncoderReranker(IHttpClientFactory clients, Uri endpoint, string api,
    string? model, string? key, int timeoutMs, double? minScore = null, int maxConcurrency = 2,
    ILogger<HttpCrossEncoderReranker>? logger = null,
    int? queueTimeoutMs = null,
    double fallbackMinVectorScore = 0.25) : IReranker
{
    private const int MaxRerankPassageChars = 2200;

    // Process-wide bulkhead calibrated by live TEI INT8 CPU benchmark (conc=2 prevents 15s multi-branch timeouts).
    private readonly SemaphoreSlim _bulkhead = new(Math.Clamp(maxConcurrency, 1, 64), Math.Clamp(maxConcurrency, 1, 64));

    public bool IsEnabled => true;

    public async Task<RerankOutcome> RerankAsync(string query, IReadOnlyList<RetrievalResult> candidates,
        int topK, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var count = Math.Min(topK, candidates.Count);
        if (count <= 0 || candidates.Count == 0) return new(candidates.Take(count).ToArray(), 0, false, false);
        using var activity = DocMindTelemetry.ActivitySource.StartActivity("retrieval.rerank");
        var clock = Stopwatch.StartNew();
        var effectiveQueueTimeoutMs = Math.Clamp(queueTimeoutMs ?? timeoutMs, 100, 60_000);
        var effectiveHttpTimeoutMs = Math.Clamp(timeoutMs, 100, 60_000);
        var phase = "init";
        try
        {
            using var client = clients.CreateClient("CrossEncoder");
            client.MaxResponseContentBufferSize = 1024 * 1024;
            var passages = candidates.Select(FormatPassage).ToArray();
            var tei = api == "tei";
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = tei ? JsonContent.Create(new { query, texts = passages, truncate = true })
                    : JsonContent.Create(new { query, documents = passages, model, top_n = count })
            };
            if (!string.IsNullOrWhiteSpace(key))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

            phase = "queue";
            var queueSw = Stopwatch.StartNew();
            using (var queueDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                queueDeadline.CancelAfter(effectiveQueueTimeoutMs);
                await _bulkhead.WaitAsync(queueDeadline.Token);
            }
            queueSw.Stop();
            DocMindTelemetry.StepDurationMs.Record(queueSw.ElapsedMilliseconds, new KeyValuePair<string, object?>("step", "rerank_queue"));

            phase = "http";
            var httpSw = Stopwatch.StartNew();
            using var httpDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            httpDeadline.CancelAfter(effectiveHttpTimeoutMs);
            using var response = await SendUnderBulkheadAsync(client, request, httpDeadline.Token);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(httpDeadline.Token));
            httpSw.Stop();
            DocMindTelemetry.StepDurationMs.Record(httpSw.ElapsedMilliseconds, new KeyValuePair<string, object?>("step", "rerank_http"));
            var rows = tei ? json.RootElement : json.RootElement.GetProperty("results");
            if (rows.GetArrayLength() > candidates.Count)
                throw new InvalidDataException();
            var scores = new Dictionary<int, double>();
            foreach (var row in rows.EnumerateArray())
            {
                var index = row.GetProperty("index").GetInt32();
                var score = row.GetProperty(tei ? "score" : "relevance_score").GetDouble();
                if ((uint)index >= candidates.Count || !double.IsFinite(score) || !scores.TryAdd(index, score))
                    throw new InvalidDataException();
            }
            httpDeadline.Token.ThrowIfCancellationRequested();
            var topScore = scores.Count > 0 ? (double?)Math.Round(scores.Values.Max(), 6) : null;
            var rankedPairs = scores.OrderByDescending(p => p.Value).ThenBy(p => p.Key)
                .Take(count)
                .Select(p => (Item: candidates[p.Key], Score: Math.Round(p.Value, 6)))
                .ToArray();
            var scoreMap = new Dictionary<Guid, double>(rankedPairs.Length);
            foreach (var pair in rankedPairs)
                scoreMap.TryAdd(pair.Item.ChunkId, pair.Score);

            if (minScore is double threshold && double.IsFinite(threshold))
            {
                var kept = rankedPairs.Where(pair => pair.Score >= threshold).Select(pair => pair.Item).ToArray();
                return new(kept, clock.ElapsedMilliseconds, true, false,
                    CutoffApplied: true, FilteredCount: rankedPairs.Length - kept.Length, TopScore: topScore, Scores: scoreMap);
            }

            return new(rankedPairs.Select(pair => pair.Item).ToArray(), clock.ElapsedMilliseconds, true, false,
                CutoffApplied: false, FilteredCount: 0, TopScore: topScore, Scores: scoreMap);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException
            or OperationCanceledException or KeyNotFoundException or FormatException or InvalidDataException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            var reason = ClassifyFallbackReason(ex, phase);
            activity?.SetTag("rerank.fallback", reason);
            DocMindTelemetry.RerankerFallback.Add(
                1,
                new KeyValuePair<string, object?>("reason", reason),
                new KeyValuePair<string, object?>("api", api));
            logger?.LogWarning(
                "Cross-encoder reranker fallback triggered (reason={Reason}, api={Api}, elapsedMs={ElapsedMs}, candidates={CandidateCount})",
                reason, api, clock.ElapsedMilliseconds, candidates.Count);

            var fallbackCandidates = candidates.Take(count).ToArray();
            if (minScore is double threshold && double.IsFinite(threshold))
            {
                var floor = double.IsFinite(fallbackMinVectorScore) ? Math.Clamp(fallbackMinVectorScore, 0.0, 1.0) : 0.25;
                var kept = fallbackCandidates
                    .Where(c => c.LexicalScore > 0 || c.VectorScore >= floor)
                    .ToArray();
                return new(kept, clock.ElapsedMilliseconds, false, true,
                    CutoffApplied: true,
                    FilteredCount: fallbackCandidates.Length - kept.Length);
            }

            return new(fallbackCandidates, clock.ElapsedMilliseconds, false, true);
        }
    }

    private static string ClassifyFallbackReason(Exception ex, string phase) => ex switch
    {
        OperationCanceledException or TimeoutException when phase == "queue" => "bulkhead_queue_timeout",
        OperationCanceledException or TimeoutException when phase == "http" => "http_timeout",
        OperationCanceledException or TimeoutException => "timeout",
        HttpRequestException => "http_error",
        JsonException or InvalidDataException or FormatException or KeyNotFoundException => "invalid_response",
        IOException => "io_error",
        _ => "invalid_operation"
    };

    private async Task<HttpResponseMessage> SendUnderBulkheadAsync(
        HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await client.SendAsync(request, ct);
        }
        finally
        {
            _bulkhead.Release();
        }
    }

    internal static string FormatPassage(RetrievalResult candidate)
    {
        var parts = new List<string>(3);
        var cleanXpath = SimplifyXpath(candidate.SourceMeta?.Xpath);
        if (!string.IsNullOrWhiteSpace(cleanXpath))
            parts.Add(cleanXpath);
        if (!string.IsNullOrWhiteSpace(candidate.SourceMeta?.Sheet))
            parts.Add($"Sheet: {candidate.SourceMeta.Sheet}");
        var section = candidate.SectionTitle?.Trim();
        if (!string.IsNullOrWhiteSpace(section)
            && (cleanXpath is null || !cleanXpath.EndsWith(section, StringComparison.OrdinalIgnoreCase))
            && !string.Equals(section, candidate.FileName, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(section, Path.GetFileNameWithoutExtension(candidate.FileName), StringComparison.OrdinalIgnoreCase))
        {
            parts.Add(section);
        }

        // Compact HTML tables to structured plain text ONLY for the cross-encoder payload;
        // original HTML stays untouched on candidate.Content for LLM synthesis and citations.
        var body = CompactHtmlTablesForRerank(candidate.Content);
        var formatted = parts.Count == 0 ? body : $"[{string.Join(" | ", parts)}]\n{body}";
        return TruncateSafe(formatted, MaxRerankPassageChars);
    }

    internal static string CompactHtmlTablesForRerank(string content)
    {
        if (string.IsNullOrEmpty(content) || !content.Contains("<table", StringComparison.OrdinalIgnoreCase))
            return content;

        var converted = HtmlTableRegex().Replace(content, match =>
        {
            var sb = new StringBuilder(Math.Min(match.Length, MaxRerankPassageChars));
            foreach (Match rowMatch in HtmlRowRegex().Matches(match.Value))
            {
                var cellMatches = HtmlCellRegex().Matches(rowMatch.Groups[1].Value);
                if (cellMatches.Count == 0) continue;

                var cells = new List<string>(cellMatches.Count);
                var anyNonEmpty = false;
                foreach (Match cellMatch in cellMatches)
                {
                    var raw = HtmlBreakRegex().Replace(cellMatch.Groups[1].Value, " ");
                    raw = HtmlTagRegex().Replace(raw, " ");
                    raw = WebUtility.HtmlDecode(raw);
                    raw = MultiWhitespaceRegex().Replace(raw, " ").Trim();
                    if (raw.Length > 0) anyNonEmpty = true;
                    cells.Add(raw);
                }

                if (!anyNonEmpty) continue;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(string.Join(" | ", cells));
                if (sb.Length >= MaxRerankPassageChars) break;
            }
            return sb.ToString();
        });

        return MultiBlankLinesRegex().Replace(converted, "\n\n").Trim();
    }

    private static string TruncateSafe(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars) return text;
        var len = char.IsHighSurrogate(text[maxChars - 1]) ? maxChars - 1 : maxChars;
        return text[..len];
    }

    private static string? SimplifyXpath(string? xpath)
    {
        if (string.IsNullOrWhiteSpace(xpath)) return null;
        var steps = xpath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (steps.Length == 0) return null;
        var cleaned = new List<string>(steps.Length);
        foreach (var step in steps)
        {
            var match = LocalNameStep().Match(step);
            if (match.Success)
                cleaned.Add($"{match.Groups[1].Value}{match.Groups[2].Value}");
            else
                cleaned.Add(step);
        }
        return cleaned.Count == 0 ? null : string.Join(" / ", cleaned);
    }

    [GeneratedRegex(@"^\*\[local-name\(\)='([^']+)'[^\]]*\](\[\d+\])?$", RegexOptions.CultureInvariant)]
    private static partial Regex LocalNameStep();

    [GeneratedRegex(@"<table\b[^>]*>[\s\S]*?</table>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTableRegex();

    [GeneratedRegex(@"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlRowRegex();

    [GeneratedRegex(@"<t[hd]\b[^>]*>([\s\S]*?)</t[hd]>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlCellRegex();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlBreakRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex MultiWhitespaceRegex();

    [GeneratedRegex(@"\n{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex MultiBlankLinesRegex();
}
