using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DocMind.Application.Services;
using DocMind.Domain.Models;

namespace DocMind.Infrastructure.AI;

public sealed class HttpCrossEncoderReranker(IHttpClientFactory clients, Uri endpoint, string api,
    string? model, string? key, int timeoutMs, double? minScore = null) : IReranker
{
    public bool IsEnabled => true;

    public async Task<RerankOutcome> RerankAsync(string query, IReadOnlyList<RetrievalResult> candidates,
        int topK, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var count = Math.Min(topK, candidates.Count);
        if (count <= 0 || candidates.Count == 0) return new(candidates.Take(count).ToArray(), 0, false, false);
        using var activity = DocMindTelemetry.ActivitySource.StartActivity("retrieval.rerank");
        var clock = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeoutMs);
        try
        {
            using var client = clients.CreateClient("CrossEncoder");
            client.MaxResponseContentBufferSize = 1024 * 1024;
            var passages = candidates.Select(c => c.Content).ToArray();
            var tei = api == "tei";
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = tei ? JsonContent.Create(new { query, texts = passages, truncate = true })
                    : JsonContent.Create(new { query, documents = passages, model, top_n = count })
            };
            if (!string.IsNullOrWhiteSpace(key))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await client.SendAsync(request, deadline.Token);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(deadline.Token));
            var rows = tei ? json.RootElement : json.RootElement.GetProperty("results");
            if (rows.GetArrayLength() < count || rows.GetArrayLength() > candidates.Count)
                throw new InvalidDataException();
            var scores = new Dictionary<int, double>();
            foreach (var row in rows.EnumerateArray())
            {
                var index = row.GetProperty("index").GetInt32();
                var score = row.GetProperty(tei ? "score" : "relevance_score").GetDouble();
                if ((uint)index >= candidates.Count || !double.IsFinite(score) || !scores.TryAdd(index, score))
                    throw new InvalidDataException();
            }
            deadline.Token.ThrowIfCancellationRequested();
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
            activity?.SetTag("rerank.fallback", ex.GetType().Name);
            return new(candidates.Take(count).ToArray(), clock.ElapsedMilliseconds, false, true);
        }
    }
}
