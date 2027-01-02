using System.Diagnostics;
using System.Runtime.CompilerServices;
using DocMind.Domain.Models;
using Microsoft.Extensions.AI;

namespace DocMind.Application.Services;

internal sealed class ChatResponseStream(
    IChatClient chatClient, RagContextPolicy? ragPolicy, TimeProvider? timeProvider, Activity? activity)
{
    private const int MaxStreamStartRateLimitAttempts = 4;
    private long? _inputTokens;
    private long? _outputTokens;
    private long? _cachedInputTokens;
    private long? _ttftMs;
    private long? _generationMs;

    internal RetrievalMetrics ApplyMetrics(RetrievalMetrics metrics) => metrics with
    {
        InputTokens = _inputTokens ?? metrics.InputTokens,
        OutputTokens = _outputTokens ?? metrics.OutputTokens,
        CachedInputTokens = _cachedInputTokens ?? metrics.CachedInputTokens,
        TtftMs = _ttftMs,
        GenerationMs = _generationMs
    };

    internal async IAsyncEnumerable<string> ReadAsync(
        IReadOnlyList<ChatMessage> messages, ChatOptions? options, int citationCount, string providerName,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var filter = new StreamingCitationFilter(citationCount);
        var timeout = ResolveFirstTokenTimeoutSec(providerName);
        var elapsed = Stopwatch.StartNew();
        using var stepScope = AiStepTelemetryScope.Push("chat.answer");
        await using var stream = await OpenStreamWithRateLimitRetryAsync(messages, options, timeout, ct);
        var hasNext = stream.HasFirst;
        while (hasNext)
        {
            var update = stream.Enumerator.Current;
            foreach (var usage in update.Contents.OfType<UsageContent>())
            {
                if (usage.Details.InputTokenCount is long inp && inp > 0)
                    _inputTokens = Math.Max(_inputTokens ?? 0, inp);
                if (usage.Details.OutputTokenCount is long outp && outp > 0)
                    _outputTokens = Math.Max(_outputTokens ?? 0, outp);
                if (usage.Details.CachedInputTokenCount is long cached && cached > 0)
                {
                    _cachedInputTokens = (_cachedInputTokens ?? 0) + cached;
                    activity?.SetTag("gen_ai.usage.cached_input_tokens", _cachedInputTokens.Value);
                }
            }
            if (!string.IsNullOrEmpty(update.Text) && RecordVisibleText(filter.Process(update.Text), elapsed) is { } delta)
                yield return delta;
            hasNext = await stream.Enumerator.MoveNextAsync();
        }
        if (RecordVisibleText(filter.Flush(), elapsed) is { } tail)
            yield return tail;

        elapsed.Stop();
        _generationMs = elapsed.ElapsedMilliseconds;
        DocMindTelemetry.GenerationDurationMs.Record(_generationMs.Value);
        activity?.SetTag("docmind.chat.generation_ms", _generationMs.Value);
    }

    private string? RecordVisibleText(string delta, Stopwatch elapsed)
    {
        if (delta.Length == 0) return null;
        if (!_ttftMs.HasValue)
        {
            _ttftMs = elapsed.ElapsedMilliseconds;
            DocMindTelemetry.FirstTokenDurationMs.Record(_ttftMs.Value);
            activity?.SetTag("docmind.chat.ttft_ms", _ttftMs.Value);
        }
        return delta;
    }

    private int ResolveFirstTokenTimeoutSec(string providerName)
    {
        var isLocal = providerName.Equals("Ollama", StringComparison.OrdinalIgnoreCase);
        var configured = isLocal
            ? ragPolicy?.LocalFirstTokenTimeoutSec ?? 120
            : ragPolicy?.CloudFirstTokenTimeoutSec ?? 45;
        return Math.Clamp(configured, 5, 600);
    }

    private sealed class PendingStreamState(
        IAsyncEnumerator<ChatResponseUpdate> enumerator,
        CancellationTokenSource linkedTimeoutCts) : IAsyncDisposable
    {
        public IAsyncEnumerator<ChatResponseUpdate> Enumerator => enumerator;
        public bool HasFirst { get; set; }

        public async ValueTask DisposeAsync()
        {
            try { await enumerator.DisposeAsync(); }
            finally { linkedTimeoutCts.Dispose(); }
        }
    }

    private async Task<PendingStreamState> OpenStreamWithRateLimitRetryAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatOptions? chatOpts,
        int firstTokenTimeoutSec,
        CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var firstTokenCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            firstTokenCts.CancelAfter(TimeSpan.FromSeconds(firstTokenTimeoutSec));
            IAsyncEnumerator<ChatResponseUpdate> enumerator;
            try
            {
                enumerator = chatClient.GetStreamingResponseAsync(messages, chatOpts, cancellationToken: firstTokenCts.Token)
                    .GetAsyncEnumerator(firstTokenCts.Token);
            }
            catch
            {
                firstTokenCts.Dispose();
                throw;
            }

            var state = new PendingStreamState(enumerator, firstTokenCts);
            try
            {
                state.HasFirst = await enumerator.MoveNextAsync();
                // Disarm the first-token timeout once the stream produces its first event so long answers are never cut short.
                firstTokenCts.CancelAfter(Timeout.InfiniteTimeSpan);
                return state;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && firstTokenCts.IsCancellationRequested)
            {
                await state.DisposeAsync();
                throw new TimeoutException($"AI provider timed out waiting for the first response token after {firstTokenTimeoutSec}s.");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                && attempt < MaxStreamStartRateLimitAttempts
                && RetryPolicy.IsRateLimitedOrOverloaded(ex))
            {
                await state.DisposeAsync();
                await RetryPolicy.DelayRateLimitAsync(ex, attempt, timeProvider, ct);
            }
            catch
            {
                await state.DisposeAsync();
                throw;
            }
        }
    }
}
