using System.Runtime.CompilerServices;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Infrastructure.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DocMind.Infrastructure.AI;

internal sealed class UsageTrackingChatClient(
    IChatClient inner,
    IServiceScopeFactory scopes,
    IHttpContextAccessor httpContextAccessor,
    TimeProvider clock) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        var step = AiStepTelemetryScope.CurrentStep ?? "chat";
        RecordTokenCounters(step, response.ModelId, response.Usage);
        await UsageTelemetryRecorder.RecordAsync(
            scopes, httpContextAccessor, clock, AiUsageCategory.Chat,
            response.Usage?.InputTokenCount ?? 0,
            response.Usage?.OutputTokenCount ?? 0,
            cancellationToken);
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        long inputTokens = 0;
        long outputTokens = 0;
        long cachedTokens = 0;
        long reasoningTokens = 0;
        string? modelId = null;
        var emittedAnyDelta = false;
        try
        {
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                if (!string.IsNullOrEmpty(update.ModelId))
                    modelId = update.ModelId;
                if (!string.IsNullOrEmpty(update.Text))
                    emittedAnyDelta = true;
                foreach (var usage in update.Contents.OfType<UsageContent>())
                {
                    if (usage.Details.InputTokenCount is long i && i > 0) inputTokens = Math.Max(inputTokens, i);
                    if (usage.Details.OutputTokenCount is long o && o > 0) outputTokens = Math.Max(outputTokens, o);
                    if (usage.Details.CachedInputTokenCount is long c && c > 0) cachedTokens = Math.Max(cachedTokens, c);
                    if (usage.Details.ReasoningTokenCount is long r && r > 0) reasoningTokens = Math.Max(reasoningTokens, r);
                }
                yield return update;
            }
        }
        finally
        {
            // Do not count 0-token failed or immediately aborted streams as completed chat calls.
            if (emittedAnyDelta || inputTokens > 0 || outputTokens > 0)
            {
                var step = AiStepTelemetryScope.CurrentStep ?? "chat.stream";
                RecordTokenValues(step, modelId, inputTokens, outputTokens, cachedTokens, reasoningTokens);
                using var flushTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await UsageTelemetryRecorder.RecordAsync(
                    scopes, httpContextAccessor, clock, AiUsageCategory.Chat,
                    inputTokens, outputTokens, flushTimeout.Token);
            }
        }
    }

    private static void RecordTokenCounters(string step, string? modelId, UsageDetails? usage)
    {
        if (usage is null) return;
        RecordTokenValues(
            step,
            modelId,
            usage.InputTokenCount ?? 0,
            usage.OutputTokenCount ?? 0,
            usage.CachedInputTokenCount ?? 0,
            usage.ReasoningTokenCount ?? 0);
    }

    private static void RecordTokenValues(
        string step, string? modelId, long input, long output, long cached, long reasoning)
    {
        var model = string.IsNullOrWhiteSpace(modelId) ? "unknown" : modelId;
        if (input > 0)
            DocMindTelemetry.AiTokens.Add(input, new KeyValuePair<string, object?>("step", step),
                new KeyValuePair<string, object?>("model", model), new KeyValuePair<string, object?>("token_type", "input"));
        if (output > 0)
            DocMindTelemetry.AiTokens.Add(output, new KeyValuePair<string, object?>("step", step),
                new KeyValuePair<string, object?>("model", model), new KeyValuePair<string, object?>("token_type", "output"));
        if (cached > 0)
            DocMindTelemetry.AiTokens.Add(cached, new KeyValuePair<string, object?>("step", step),
                new KeyValuePair<string, object?>("model", model), new KeyValuePair<string, object?>("token_type", "cached_input"));
        if (reasoning > 0)
            DocMindTelemetry.AiTokens.Add(reasoning, new KeyValuePair<string, object?>("step", step),
                new KeyValuePair<string, object?>("model", model), new KeyValuePair<string, object?>("token_type", "reasoning"));
    }
}

internal sealed class UsageTrackingEmbeddingGenerator(
    IEmbeddingGenerator<string, Embedding<float>> inner,
    IServiceScopeFactory scopes,
    IHttpContextAccessor httpContextAccessor,
    TimeProvider clock) : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
{
    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var items = values as IReadOnlyList<string> ?? values.ToList();
        var generated = await base.GenerateAsync(items, options, cancellationToken);
        var tokens = generated.Usage?.InputTokenCount
            ?? generated.Usage?.TotalTokenCount
            ?? items.Sum(t => (long)EmbeddingBatchExecutor.EstimateTokens(t));
        await UsageTelemetryRecorder.RecordAsync(
            scopes, httpContextAccessor, clock, AiUsageCategory.Embedding,
            tokens, 0, cancellationToken);
        return generated;
    }
}

internal static class UsageTelemetryRecorder
{
    public static async Task RecordAsync(
        IServiceScopeFactory scopes,
        IHttpContextAccessor httpContextAccessor,
        TimeProvider clock,
        AiUsageCategory category,
        long inputTokens,
        long outputTokens,
        CancellationToken ct)
    {
        ILogger? logger = null;
        try
        {
            var httpTenant = httpContextAccessor.HttpContext?.RequestServices.GetService<ITenantContext>();
            var tenantId = OcrIngestionScope.CurrentTenantId ?? httpTenant?.TenantId;
            if (tenantId is null || tenantId.Value == Guid.Empty) return;

            var accountId = OcrIngestionScope.CurrentAccountId ?? httpTenant?.AccountId;
            using var scope = scopes.CreateScope();
            var sp = scope.ServiceProvider;
            logger = sp.GetService<ILoggerFactory>()?.CreateLogger("DocMind.UsageTelemetry");
            sp.GetRequiredService<MutableTenantContext>().Set(tenantId.Value, accountId, "System", true);
            var store = sp.GetService<IAccountUsageStore>();
            if (store is null) return;

            var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            await store.RecordUsageAsync(tenantId.Value, accountId, today, category, inputTokens, outputTokens, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Usage telemetry must never fail a user request or background ingestion job.
            logger?.LogWarning(ex, "Failed to record {Category} AI usage telemetry ({FailureType}).", category, ex.GetType().Name);
        }
    }
}
