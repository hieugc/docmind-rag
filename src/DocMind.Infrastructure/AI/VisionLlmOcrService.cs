using System.Security.Cryptography;
using System.Text.Json;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using DocMind.Infrastructure.Auth;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.AI;

public sealed class VisionLlmOcrService(
    IChatClient chatClient,
    IServiceScopeFactory scopeFactory,
    IOptions<AiOptions> aiOptions,
    IOptions<AuthOptions> authOptions,
    IOptions<IngestionOptions> ingestionOptions,
    TimeProvider timeProvider,
    ILogger<VisionLlmOcrService>? logger = null,
    ISystemSettingsProvider? settingsProvider = null,
    IOcrEscalationResolver? escalationResolver = null) : ICacheableOcrService, IPageOcrService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Task<OcrResult> ExtractMarkdownAsync(
        byte[] imageBytes, string mimeType, string contextHint, CancellationToken ct = default)
        => ExtractMarkdownAsync(imageBytes, mimeType, contextHint, bypassCache: false, ct);

    public async Task<OcrResult> ExtractMarkdownAsync(
        byte[] imageBytes, string mimeType, string contextHint, bool bypassCache, CancellationToken ct = default)
        => (await ExtractPageAsync([new OcrPageImageData(imageBytes, mimeType)], contextHint, bypassCache, ct))[0];

    public async Task<IReadOnlyList<OcrResult>> ExtractPageAsync(
        IReadOnlyList<OcrPageImageData> images, string contextHint, bool bypassCache, CancellationToken ct = default)
    {
        if (images.Count == 0) return [];
        if (images.Count > OcrPageProcessor.MaxImages
            || images.Sum(image => (long)image.Bytes.Length) > OcrPageProcessor.MaxImageBytes)
        {
            throw new InvalidDataException("OCR image batch exceeds the page image budget.");
        }

        var tenantId = OcrIngestionScope.CurrentTenantId ?? authOptions.Value.DemoTenantId;
        var accountId = OcrIngestionScope.CurrentAccountId;
        var cacheOwnerKey = OcrIngestionScope.CurrentCacheOwnerKey ?? AccessOwnership.NormalizeOwner(accountId?.ToString("D"));
        var contentHash = OcrIngestionScope.CurrentContentHash;
        using var scope = scopeFactory.CreateScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<MutableTenantContext>().Set(tenantId, accountId, "System", true, cacheOwnerKey, AccessScopeMode.SelfOnly);
        var now = timeProvider.GetUtcNow();
        var options = ingestionOptions.Value;
        var effective = settingsProvider is not null ? await settingsProvider.GetCurrentAsync(ct) : null;
        var maxPagesPerFile = effective?.MaxOcrPagesPerFile ?? options.MaxOcrPagesPerFile;
        var maxPagesPerDay = effective?.MaxOcrPagesPerDay ?? options.MaxOcrPagesPerDay;
        var maxCallsPerDay = Math.Max(maxPagesPerDay, options.MaxOcrCallsPerDay);
        var visionTimeoutSec = effective?.VisionOcrTimeoutSeconds ?? options.VisionOcrTimeoutSeconds;
        var account = accountId is Guid id
            ? await services.GetRequiredService<IDocumentStore>().GetAccountByIdAsync(id, ct)
            : null;
        if (accountId.HasValue && (account is null || account.TenantId != tenantId || account.IsRevoked || account.ExpiresAtUtc <= now))
            throw new InvalidOperationException("The account that requested OCR is unavailable.");

        OcrIngestionScope.CheckFileAllowance(Math.Min(maxPagesPerFile, account?.MaxOcrPagesPerFile ?? int.MaxValue));
        var accountTotalPageLimit = account is not null
            ? (account.MaxTotalOcrPages ?? options.DefaultMaxTotalOcrPagesPerAccount)
            : (int?)null;
        var provider = effective?.OcrProvider ?? aiOptions.Value.Provider;
        var model = effective?.OcrModel ?? aiOptions.Value.ChatModel;
        if (provider.Equals("Mock", StringComparison.OrdinalIgnoreCase) && settingsProvider is not null)
        {
            var mock = new MockOcrService(ingestionOptions);
            var mockResults = new OcrResult[images.Count];
            for (var i = 0; i < images.Count; i++)
                mockResults[i] = await mock.ExtractMarkdownAsync(images[i].Bytes, images[i].MimeType, contextHint, bypassCache, ct);
            return mockResults;
        }
        var prompts = OcrIngestionScope.Prompts ?? services.GetRequiredService<PromptSession>();
        var pinnedPolicies = new Dictionary<string, PromptVersion>(StringComparer.Ordinal);
        async Task<PromptVersion> PinTaskAsync(string taskName)
        {
            if (!pinnedPolicies.TryGetValue(taskName, out var found))
                pinnedPolicies[taskName] = found = await prompts.PinAsync(taskName, ct);
            return found;
        }
        var telemetry = OcrIngestionScope.CurrentBatchTelemetry;
        var cache = services.GetRequiredService<IOcrCacheStore>();
        var needsReviewThreshold = effective?.NeedsReviewThreshold ?? options.NeedsReviewThreshold;
        var escalationTarget = escalationResolver is null ? null : await escalationResolver.TryResolveAsync(provider, model, ct);
        var verifier = escalationTarget ?? (Client: chatClient, Provider: provider, Model: model);
        var results = new OcrResult[images.Count];
        var pending = new List<PendingOcrItem>();

        for (var i = 0; i < images.Count; i++)
        {
            var image = images[i];
            var taskName = PromptTaskFor(image.SourceMeta?.RegionType);
            var policy = await PinTaskAsync(taskName);
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            digest.AppendData(System.Text.Encoding.UTF8.GetBytes(FormattableString.Invariant(
                $"{taskName}:{policy.Version}:{policy.Hash}:{image.MimeType}:{image.SourceMeta?.RegionType}:")));
            digest.AppendData(image.Bytes);
            var hash = Convert.ToHexStringLower(digest.GetHashAndReset());
            var entry = bypassCache ? null : await cache.GetAsync(tenantId, hash, provider, model, ct);
            var cached = entry is null ? null : ReadCache(entry, image.SourceMeta?.RegionType, needsReviewThreshold,
                verifier.Provider, verifier.Model);
            if (cached is null)
                pending.Add(new PendingOcrItem(i, hash, image, taskName, policy));
            else
            {
                results[i] = cached;
                if (telemetry is not null && i < telemetry.Regions.Length)
                    telemetry.Regions[i] = new OcrRegionTelemetry(taskName, policy.Version, policy.Hash,
                        CacheHit: true, Attempts: 0, Outcome: "Pass", ErrorMessage: null,
                        Escalated: cached.AmountVerified && escalationTarget is not null,
                        EscalationReason: cached.AmountVerified ? OcrAmountReview.Unverified : null,
                        EscalatedModel: cached.AmountVerified ? $"{verifier.Provider}:{verifier.Model}" : null);
            }
        }

        if (pending.Count == 0) return results;

        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var limit = Math.Min(maxPagesPerDay, account?.MaxOcrPagesPerDay ?? int.MaxValue);
        var usageStore = services.GetRequiredService<IOcrUsageStore>();
        var accountUsageStore = services.GetService<IAccountUsageStore>();
        if (OcrIngestionScope.IsLayoutPipelineActive)
        {
            var physicalPage = pending[0].Image.SourceMeta?.Page ?? 1;
            if (OcrIngestionScope.TryClaimPhysicalPageForRun(physicalPage))
            {
                if (!await usageStore.TryReservePhysicalPageAsync(today, limit, accountTotalPageLimit, ct))
                {
                    var reset = new DateTimeOffset(today.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                    throw new OcrQuotaExceededException($"OCR daily limit of {limit} pages exceeded.", reset);
                }
            }
        }
        else if (account is not null && OcrIngestionScope.TryClaimPhysicalPageForRun(pending[0].Image.SourceMeta?.Page ?? 1))
        {
            if (accountTotalPageLimit is int totalCap && account.TotalOcrPagesUsed >= totalCap)
                throw new AccountTotalOcrQuotaException(totalCap);
            if (accountUsageStore is not null)
                await accountUsageStore.RecordUsageAsync(tenantId, accountId, today, AiUsageCategory.Ocr, 0, 0, ct);
        }
        var maxEscalationsPerPage = Math.Clamp(options.MaxOcrEscalationsPerPage, 0, 20);
        var maxEscalationsPerDoc = Math.Clamp(options.MaxOcrEscalationsPerDocument, 0, 200);

        async Task ProcessSliceAsync(IReadOnlyList<PendingOcrItem> slice, int priorAttempts)
        {
            var distinctPolicies = slice.Select(p => (p.TaskName, p.Policy.Template.Body))
                .DistinctBy(p => p.TaskName).ToArray();
            var systemPolicy = distinctPolicies.Length == 1
                ? distinctPolicies[0].Body
                : string.Join("\n\n", distinctPolicies.Select(p => $"[{p.TaskName}]\n{p.Body}"));
            var messages = BuildMessages(systemPolicy, slice.Select(p => p.Image).ToArray());

            IReadOnlyList<OcrResult>? extracted = null;
            var operationId = Guid.NewGuid();
            var maxAttempts = slice.Count == 1 ? 2 : 1;
            const int maxRateLimitAttempts = 6;
            var usedAttempts = 0;
            var nonRateLimitAttempts = 0;
            var rateLimitAttempts = 0;

            while (nonRateLimitAttempts < maxAttempts)
            {
                var attempt = nonRateLimitAttempts + 1;
                usedAttempts++;
                var totalAttempts = priorAttempts + usedAttempts;
                if (telemetry is not null) telemetry.Attempts = Math.Max(telemetry.Attempts, totalAttempts);
                ct.ThrowIfCancellationRequested();
                try
                {
                    var reservedCall = OcrIngestionScope.IsLayoutPipelineActive
                        ? await usageStore.TryReserveOcrApiCallAsync(today, maxCallsPerDay, ct)
                        : await usageStore.TryReservePageAsync(today, limit, ct);
                    if (!reservedCall)
                    {
                        var reset = new DateTimeOffset(today.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                        throw new OcrQuotaExceededException(
                            OcrIngestionScope.IsLayoutPipelineActive
                                ? $"OCR daily call limit of {maxCallsPerDay} calls exceeded."
                                : $"OCR daily limit of {limit} pages exceeded.",
                            reset);
                    }
                    var needsExpandedBudget = slice.Any(p =>
                        string.Equals(p.Image.SourceMeta?.RegionType, "table", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(p.Image.SourceMeta?.RegionType, "full_page", StringComparison.OrdinalIgnoreCase));
                    // Dense tables and uncropped full-page Vision OCR need higher latency & 8192 output token budgets.
                    var effectiveTimeoutSec = needsExpandedBudget && visionTimeoutSec >= 15
                        ? Math.Clamp(Math.Max(visionTimeoutSec, 90), 1, 300)
                        : Math.Clamp(visionTimeoutSec, 1, 300);
                    var callOptions = needsExpandedBudget ? new ChatOptions { MaxOutputTokens = 8192 } : null;
                    using var callTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    callTimeout.CancelAfter(TimeSpan.FromSeconds(effectiveTimeoutSec));
                    var response = await chatClient.GetResponseAsync(messages, callOptions, cancellationToken: callTimeout.Token);
                    ct.ThrowIfCancellationRequested();
                    if (accountUsageStore is not null)
                    {
                        await accountUsageStore.RecordUsageAsync(
                            tenantId, accountId, today, AiUsageCategory.Ocr,
                            response.Usage?.InputTokenCount ?? 0, response.Usage?.OutputTokenCount ?? 0, ct);
                    }
                    var truncated = response.FinishReason == ChatFinishReason.Length;
                    extracted = ParseResponse(response.Text ?? string.Empty, slice.Count);
                    if (truncated)
                        extracted = extracted.Select(r => r with { IsTruncated = true }).ToArray();
                    if (!extracted.Any(result => result.Warning == "Unstructured Vision OCR response"))
                    {
                        if (totalAttempts > 1)
                            logger?.LogWarning(new EventId(42701, "Retry"), "Vision OCR {OperationId} attempt {Attempt} {Outcome}", operationId, totalAttempts, "success");
                        break;
                    }
                    nonRateLimitAttempts++;
                    logger?.LogWarning(new EventId(42701, "Retry"), "Vision OCR {OperationId} attempt {Attempt} {Outcome} ({FailureType})", operationId, totalAttempts, attempt == maxAttempts ? "exhausted" : "retry", "InvalidData");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && RetryPolicy.IsRateLimitedOrOverloaded(ex))
                {
                    rateLimitAttempts++;
                    logger?.LogWarning(new EventId(42701, "Retry"),
                        "Vision OCR {OperationId} attempt {Attempt} {Outcome} ({FailureType})",
                        operationId, totalAttempts, rateLimitAttempts >= maxRateLimitAttempts ? "exhausted" : "retry", FormatExceptionType(ex));
                    if (rateLimitAttempts >= maxRateLimitAttempts)
                    {
                        RecordBatchFailure(telemetry, slice, totalAttempts, SafeDiagnosticError(ex));
                        throw;
                    }
                    // Never bisect on 429/503: splitting multi-image batches amplifies upstream RPM pressure.
                    await RetryPolicy.DelayRateLimitAsync(ex, rateLimitAttempts, timeProvider, ct);
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    nonRateLimitAttempts++;
                    logger?.LogWarning(new EventId(42701, "Retry"), "Vision OCR {OperationId} attempt {Attempt} {Outcome} ({FailureType})", operationId, totalAttempts, slice.Count == 1 && attempt == maxAttempts ? "exhausted" : "retry", "Timeout");
                    if (slice.Count > 1)
                    {
                        await BisectSliceAsync(slice, totalAttempts);
                        return;
                    }
                    if (attempt == maxAttempts)
                    {
                        RecordBatchFailure(telemetry, slice, totalAttempts, "TimeoutException: Vision OCR call timed out.");
                        throw new TimeoutException("Vision OCR call timed out.", ex);
                    }
                    await RetryPolicy.DelayAsync(ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && (ex is InvalidDataException or ArgumentOutOfRangeException || RetryPolicy.IsTransient(ex)))
                {
                    nonRateLimitAttempts++;
                    logger?.LogWarning(new EventId(42701, "Retry"), ex is System.ClientModel.ClientResultException ? null : ex,
                        "Vision OCR {OperationId} attempt {Attempt} {Outcome} ({FailureType})",
                        operationId, totalAttempts, slice.Count == 1 && attempt == maxAttempts ? "exhausted" : "retry", FormatExceptionType(ex));
                    if (slice.Count > 1)
                    {
                        // Small local VLMs frequently drop JSON array indices or emit malformed completions on multi-image batches; split down toward 1-image calls instead of failing the document.
                        if (RetryPolicy.IsTransient(ex)) await RetryPolicy.DelayAsync(ct);
                        await BisectSliceAsync(slice, totalAttempts);
                        return;
                    }
                    if (attempt == maxAttempts)
                    {
                        if (ex is ArgumentOutOfRangeException)
                        {
                            // Tolerate an isolated SDK/provider indexing anomaly on a single small crop rather than failing an entire multi-page PDF.
                            extracted = [new OcrResult(string.Empty, 0, "Unreadable OCR response")];
                            break;
                        }
                        RecordBatchFailure(telemetry, slice, totalAttempts, SafeDiagnosticError(ex));
                        throw;
                    }
                    if (RetryPolicy.IsTransient(ex) || ex is ArgumentOutOfRangeException) await RetryPolicy.DelayAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    ct.ThrowIfCancellationRequested();
                    logger?.LogWarning(new EventId(42701, "Retry"), ex is System.ClientModel.ClientResultException ? null : ex,
                        "Vision OCR {OperationId} attempt {Attempt} {Outcome} ({FailureType})", operationId, totalAttempts, "failed", FormatExceptionType(ex));
                    RecordBatchFailure(telemetry, slice, totalAttempts, SafeDiagnosticError(ex));
                    throw;
                }
            }

            if (extracted is null)
            {
                RecordBatchFailure(telemetry, slice, priorAttempts + usedAttempts, "InvalidDataException: Vision OCR did not produce a result.");
                throw new InvalidDataException("Vision OCR did not produce a result.");
            }

            for (var i = 0; i < slice.Count; i++)
            {
                var item = slice[i];
                var raw = extracted[i];
                var regionType = item.Image.SourceMeta?.RegionType;
                var isFullPage = string.Equals(regionType, "full_page", StringComparison.OrdinalIgnoreCase);
                var validation = OcrQualityValidator.Validate(
                    raw.MarkdownText, regionType, raw.Confidence, needsReviewThreshold,
                    ignoreScalarConfidence: isFullPage, isTruncated: raw.IsTruncated);
                if (!validation.IsValid)
                    DocMindTelemetry.OcrValidationFailure.Add(1,
                        new KeyValuePair<string, object?>("region_type", regionType ?? "unknown"),
                        new KeyValuePair<string, object?>("reason", validation.FailureReason ?? "unknown"));
                var result = validation.IsValid
                    ? raw
                    : raw with { Confidence = validation.AdjustedConfidence, Warning = raw.Warning ?? validation.FailureReason };

                var itemAttempts = priorAttempts + usedAttempts;
                var escalated = false;
                string? escalationReason = null;
                string? escalatedModel = null;
                var pageNumber = item.Image.SourceMeta?.Page ?? OcrIngestionScope.CurrentPageNumber;
                if (validation.FailureReason == OcrAmountReview.Unverified)
                {
                    escalationReason = OcrAmountReview.Unverified;
                    if (OcrIngestionScope.TryReserveEscalation(maxEscalationsPerPage, maxEscalationsPerDoc))
                    {
                        // A cache hit for the same pixels is not an independent second reading.
                        var (second, attempted) = await TryExecuteSingleRegionAsync(
                            verifier.Client, verifier.Provider, verifier.Model, item, bypassCache: true, cache, tenantId,
                            accountId, usageStore, accountUsageStore, today, limit, maxCallsPerDay, visionTimeoutSec, ct,
                            verifyAmount: true);
                        if (attempted)
                        {
                            itemAttempts++;
                            escalated = escalationTarget is not null;
                            escalatedModel = $"{verifier.Provider}:{verifier.Model}";
                            if (escalated)
                                DocMindTelemetry.OcrEscalation.Add(1, new KeyValuePair<string, object?>("reason", OcrAmountReview.Unverified));
                        }
                        result = attempted
                            ? VerifyAmount(result, second, regionType, needsReviewThreshold)
                            : result with { ValidationWarning = "AmountVerificationQuota" };
                    }
                    else
                    {
                        result = result with { ValidationWarning = "AmountVerificationLimit" };
                    }
                }
                // Never route escalation/retry on scalar VLM confidence — escalate only on deterministic
                // structural defects, truncation, or unstructured output.
                else if (!validation.IsValid || raw.Warning == "Unstructured Vision OCR response")
                {
                    var triggerReason = !validation.IsValid
                        ? validation.FailureReason!
                        : "UnstructuredResponse";

                    if (escalationTarget is { } esc && OcrIngestionScope.TryReserveEscalation(maxEscalationsPerPage, maxEscalationsPerDoc))
                    {
                        var (escRaw, escAttempted) = await TryExecuteSingleRegionAsync(
                            esc.Client, esc.Provider, esc.Model, item, bypassCache, cache, tenantId,
                            accountId, usageStore, accountUsageStore, today, limit, maxCallsPerDay, visionTimeoutSec, ct);
                        if (escAttempted) itemAttempts++;
                        if (escRaw is not null)
                        {
                            var escVal = OcrQualityValidator.Validate(
                                escRaw.MarkdownText, regionType, escRaw.Confidence, needsReviewThreshold,
                                ignoreScalarConfidence: isFullPage, isTruncated: escRaw.IsTruncated);
                            var escResult = escVal.IsValid
                                ? escRaw
                                : escRaw with { Confidence = escVal.AdjustedConfidence, Warning = escRaw.Warning ?? escVal.FailureReason };
                            if (IsEscalationImprovement(validation, result, escVal, escResult))
                            {
                                result = escResult;
                                validation = escVal;
                                escalated = true;
                                escalationReason = triggerReason;
                                escalatedModel = $"{esc.Provider}:{esc.Model}";
                                DocMindTelemetry.OcrEscalation.Add(1, new KeyValuePair<string, object?>("reason", triggerReason));
                                if (!escRaw.CacheHit && escVal.IsValid && !escVal.ForceNeedsReview
                                    && !string.IsNullOrWhiteSpace(escResult.MarkdownText)
                                    && escResult.Warning != "Unstructured Vision OCR response")
                                {
                                    await TryWriteCacheAsync(cache, new OcrCacheEntry
                                    {
                                        TenantId = tenantId,
                                        CacheOwnerKey = cacheOwnerKey,
                                        ContentHash = contentHash,
                                        PageNumber = pageNumber,
                                        ImageHash = item.Hash,
                                        Provider = esc.Provider,
                                        Model = esc.Model,
                                        MarkdownText = escResult.MarkdownText,
                                        Confidence = escResult.Confidence,
                                        Warning = escResult.Warning
                                    }, ct);
                                }
                            }
                        }
                    }
                    else if (escalationTarget is null && slice.Count > 1)
                    {
                        var (isoRaw, isoAttempted) = await TryExecuteSingleRegionAsync(
                            chatClient, provider, model, item, bypassCache: true, cache, tenantId,
                            accountId, usageStore, accountUsageStore, today, limit, maxCallsPerDay, visionTimeoutSec, ct);
                        if (isoAttempted) itemAttempts++;
                        if (isoRaw is not null)
                        {
                            var isoVal = OcrQualityValidator.Validate(
                                isoRaw.MarkdownText, regionType, isoRaw.Confidence, needsReviewThreshold,
                                ignoreScalarConfidence: isFullPage, isTruncated: isoRaw.IsTruncated);
                            var isoResult = isoVal.IsValid
                                ? isoRaw
                                : isoRaw with { Confidence = isoVal.AdjustedConfidence, Warning = isoRaw.Warning ?? isoVal.FailureReason };
                            if (IsEscalationImprovement(validation, result, isoVal, isoResult))
                            {
                                result = isoResult;
                                validation = isoVal;
                            }
                        }
                    }
                }

                result = OcrQualityValidator.Apply(result, validation, needsReviewThreshold, ignoreScalarConfidence: isFullPage);
                results[item.Index] = result;
                if (telemetry is not null && item.Index < telemetry.Regions.Length)
                {
                    var outcome = result.Warning == "Unstructured Vision OCR response"
                        ? "Unstructured"
                        : string.IsNullOrWhiteSpace(result.MarkdownText) ? "Empty" : "Pass";
                    telemetry.Regions[item.Index] = new OcrRegionTelemetry(
                        item.TaskName, item.Policy.Version, item.Policy.Hash,
                        CacheHit: result.CacheHit, Attempts: itemAttempts, Outcome: outcome,
                        ErrorMessage: outcome == "Unstructured" || !validation.IsValid ? (result.Warning ?? validation.FailureReason) : null,
                        ValidationWarning: result.ValidationWarning,
                        Escalated: escalated,
                        EscalationReason: escalationReason,
                        EscalatedModel: escalatedModel);
                }

                if ((!escalated || escalationReason == OcrAmountReview.Unverified) && validation.IsValid
                    && !string.IsNullOrWhiteSpace(result.MarkdownText)
                    && result.Warning != "Unstructured Vision OCR response")
                {
                    await TryWriteCacheAsync(cache, new OcrCacheEntry
                    {
                        TenantId = tenantId,
                        CacheOwnerKey = cacheOwnerKey,
                        ContentHash = contentHash,
                        PageNumber = pageNumber,
                        ImageHash = item.Hash,
                        Provider = provider,
                        Model = model,
                        MarkdownText = result.MarkdownText,
                        Confidence = result.Confidence,
                        Warning = result.AmountVerified
                            ? VerificationStamp(verifier.Provider, verifier.Model, needsReviewThreshold, result.MarkdownText)
                            : result.Warning
                    }, ct);
                }
            }
        }

        async Task BisectSliceAsync(IReadOnlyList<PendingOcrItem> slice, int attemptsSoFar)
        {
            var mid = slice.Count / 2;
            await ProcessSliceAsync(slice.Take(mid).ToArray(), attemptsSoFar);
            await ProcessSliceAsync(slice.Skip(mid).ToArray(), attemptsSoFar);
        }

        await ProcessSliceAsync(pending, 0);
        return results;
    }

    private async Task<(OcrResult? Result, bool Attempted)> TryExecuteSingleRegionAsync(
        IChatClient client,
        string targetProvider,
        string targetModel,
        PendingOcrItem item,
        bool bypassCache,
        IOcrCacheStore cache,
        Guid tenantId,
        Guid? accountId,
        IOcrUsageStore usageStore,
        IAccountUsageStore? accountUsageStore,
        DateOnly today,
        int limit,
        int maxCallsPerDay,
        int visionTimeoutSec,
        CancellationToken ct,
        bool verifyAmount = false)
    {
        ct.ThrowIfCancellationRequested();
        if (!bypassCache)
        {
            var cached = await cache.GetAsync(tenantId, item.Hash, targetProvider, targetModel, ct);
            if (cached is not null && ReadCache(cached, item.Image.SourceMeta?.RegionType, 0) is { } reusable)
                return (reusable, false);
        }

        // The isolated price check is already the second read. On failure, flag it for review.
        var maxAttempts = verifyAmount ? 1 : 4;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var allowed = OcrIngestionScope.IsLayoutPipelineActive
                    ? await usageStore.TryReserveOcrApiCallAsync(today, maxCallsPerDay, ct)
                    : await usageStore.TryReservePageAsync(today, limit, ct);
                if (!allowed)
                    return (null, false);

                var messages = BuildMessages(item.Policy.Template.Body, [item.Image]);
                if (verifyAmount)
                    messages[1].Contents.Insert(1, new TextContent(
                        "Read each monetary amount digit by digit from the image. Mark crossed-out amounts with ~~...~~, " +
                        "preserve cancellation stamps and separate any active amount. Never guess obscured digits."));
                var needsExpandedBudget = string.Equals(item.Image.SourceMeta?.RegionType, "table", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(item.Image.SourceMeta?.RegionType, "full_page", StringComparison.OrdinalIgnoreCase);
                var effectiveTimeoutSec = needsExpandedBudget && visionTimeoutSec >= 15
                    ? Math.Clamp(Math.Max(visionTimeoutSec, 90), 1, 300)
                    : Math.Clamp(visionTimeoutSec, 1, 300);
                var callOptions = needsExpandedBudget ? new ChatOptions { MaxOutputTokens = 8192 } : null;
                using var callTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                callTimeout.CancelAfter(TimeSpan.FromSeconds(effectiveTimeoutSec));
                var response = await client.GetResponseAsync(messages, callOptions, cancellationToken: callTimeout.Token);
                ct.ThrowIfCancellationRequested();
                if (accountUsageStore is not null)
                {
                    await accountUsageStore.RecordUsageAsync(
                        tenantId, accountId, today, AiUsageCategory.Ocr,
                        response.Usage?.InputTokenCount ?? 0, response.Usage?.OutputTokenCount ?? 0, ct);
                }
                var parsedSingle = ParseResponse(response.Text ?? string.Empty, 1)[0];
                if (response.FinishReason == ChatFinishReason.Length)
                    parsedSingle = parsedSingle with { IsTruncated = true };
                return (parsedSingle, true);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && attempt < maxAttempts && RetryPolicy.IsRateLimitedOrOverloaded(ex))
            {
                logger?.LogWarning("OCR single-region recovery retrying ({FailureType})", FormatExceptionType(ex));
                await RetryPolicy.DelayRateLimitAsync(ex, attempt, timeProvider, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger?.LogWarning("OCR single-region recovery failed ({FailureType})", FormatExceptionType(ex));
                return (null, true);
            }
        }

        return (null, true);
    }

    private static OcrResult VerifyAmount(OcrResult first, OcrResult? second, string? regionType, double threshold)
    {
        if (second is null || first.Warning is not null || second.Warning is not null
            || !OcrQualityValidator.Validate(second.MarkdownText, regionType, second.Confidence, threshold,
                ignoreScalarConfidence: true, isTruncated: second.IsTruncated).IsValid)
            return first with { ValidationWarning = "AmountVerificationUnavailable" };

        if (!OcrAmountReview.Agree(first.MarkdownText, second.MarkdownText))
            return first with { ValidationWarning = "AmountVerificationConflict" };

        return first with { AmountVerified = true };
    }

    // The region key still identifies the original input. Only the cache store sees this
    // policy stamp, which distinguishes corroborated amounts from pre-verification OCR.
    private static string VerificationStamp(string provider, string model, double threshold, string text)
    {
        var payload = FormattableString.Invariant($"{OcrQualityValidator.ValidatorVersion}|{provider}|{model}|{threshold:R}|{text}");
        return "VerifiedAmount:" + Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(payload)));
    }

    private static OcrResult? ReadCache(OcrCacheEntry entry, string? regionType, double threshold,
        string? verifierProvider = null, string? verifierModel = null)
    {
        var isFullPage = string.Equals(regionType, "full_page", StringComparison.OrdinalIgnoreCase);
        var validation = OcrQualityValidator.Validate(entry.MarkdownText, regionType, entry.Confidence, threshold, ignoreScalarConfidence: isFullPage);
        if (!validation.IsValid || entry.Warning == "Unstructured Vision OCR response") return null;
        var sensitive = validation.FailureReason == OcrAmountReview.Unverified;
        if (sensitive && (verifierProvider is null || verifierModel is null ||
            entry.Warning != VerificationStamp(verifierProvider, verifierModel, threshold, entry.MarkdownText)))
            return null;

        return new OcrResult(entry.MarkdownText, validation.AdjustedConfidence, sensitive ? null : entry.Warning, CacheHit: true)
        {
            AmountVerified = sensitive,
            ForceNeedsReview = validation.ForceNeedsReview && !sensitive
        };
    }

    private static bool IsEscalationImprovement(
        OcrValidationResult priorVal,
        OcrResult priorResult,
        OcrValidationResult nextVal,
        OcrResult nextResult)
    {
        if (!nextVal.IsValid) return false;
        if (nextResult.Warning == "Unstructured Vision OCR response") return false;
        // Deterministic improvement only: never swap valid OCR output solely on higher scalar self-confidence.
        return !priorVal.IsValid || priorResult.Warning == "Unstructured Vision OCR response";
    }

    private sealed record PendingOcrItem(int Index, string Hash, OcrPageImageData Image, string TaskName, PromptVersion Policy);

    private static void RecordBatchFailure(
        OcrBatchTelemetry? telemetry,
        IReadOnlyList<PendingOcrItem> pending,
        int attempts,
        string safeError)
    {
        if (telemetry is null) return;
        telemetry.BatchError = safeError;
        foreach (var item in pending)
        {
            if (item.Index < telemetry.Regions.Length)
                telemetry.Regions[item.Index] = new OcrRegionTelemetry(
                    item.TaskName, item.Policy.Version, item.Policy.Hash,
                    CacheHit: false, Attempts: attempts, Outcome: "Failed", ErrorMessage: safeError);
        }
    }

    private static string FormatExceptionType(Exception ex) => ex switch
    {
        System.ClientModel.ClientResultException clientEx when clientEx.Status > 0
            => $"{nameof(System.ClientModel.ClientResultException)} (HTTP {clientEx.Status})",
        HttpRequestException httpEx when httpEx.StatusCode is { } code
            => $"{nameof(HttpRequestException)} (HTTP {(int)code})",
        _ => ex.GetType().Name
    };

    private static string SafeDiagnosticError(Exception ex) => ex switch
    {
        InvalidDataException => ex.Message.Length > 200 ? ex.Message[..200] : ex.Message,
        _ => $"{FormatExceptionType(ex)}: Vision OCR call failed."
    };

    internal static string PromptTaskFor(string? regionType) => OcrPageProcessor.PromptTaskFor(regionType);

    internal static ChatMessage[] BuildMessages(string policy, IReadOnlyList<OcrPageImageData> images)
    {
        var messages = new List<AIContent>
        {
            new TextContent(
                (images.Count == 1
                    ? """Return JSON: { "markdown": "...", "confidence": 0.95 }."""
                    : """Return a JSON array with one object per numbered image: { "image": 1, "markdown": "...", "confidence": 0.95 }."""))
        };
        for (var i = 0; i < images.Count; i++)
        {
            var instruction = images[i].SourceMeta?.RegionType switch
            {
                "full_page" => "Transcribe the entire page verbatim in reading order without omitting headers, footers, margin notes, footnotes, stamps, or barcodes. Use HTML <table>...</table> for tables, $$...$$ for display math, ~~...~~ for crossed-out text, and preserve all numbers and units.",
                "table" => "Output a clean HTML table preserving all numbers, units and headers.",
                "isolate_formula" => "Output display math wrapped in $$ with accurate LaTeX.",
                "figure" => "Identify the visual element accurately: for stamps or seals, transcribe all text verbatim and note ink color/status (e.g. RED VERIFIED, CANCELLED); for handwritten signatures, note the signature and any legible signer name without inventing a chart; for barcodes or QR codes, transcribe every printed digit and code verbatim; for diagrams or charts, describe structure and extract every label, axis, and numeric value.",
                "title" => "Output a Markdown heading preserving the exact title.",
                _ => "Output clean Markdown; preserve headings and de-hyphenate broken words."
            };
            messages.Add(new TextContent($"Image {i + 1}. {instruction}"));
            messages.Add(new DataContent(images[i].Bytes, images[i].MimeType));
        }

        return [new(ChatRole.System, policy), new(ChatRole.User, messages)];
    }

    internal static IReadOnlyList<OcrResult> ParseResponse(string raw, int count)
    {
        try
        {
            if (count == 1)
            {
                var trimmed = raw.Trim();
                if (LlmJsonExtractor.TryExtractObject(raw) is { } json)
                {
                    if (JsonSerializer.Deserialize<OcrJsonPayload>(json, JsonOptions) is { Markdown: not null } item)
                        return [ToResult(item)];
                    if (trimmed.StartsWith('{') && trimmed.EndsWith('}') && string.Equals(json.Trim(), trimmed, StringComparison.Ordinal))
                        throw new InvalidDataException("Vision OCR response is missing markdown.");
                }
            }
            else if (LlmJsonExtractor.TryExtractArray(raw) is { } json
                && JsonSerializer.Deserialize<OcrJsonPayload[]>(json, JsonOptions) is { } batch && batch.Length == count
                && batch.All(item => item is not null && item.Markdown is not null))
            {
                var ordered = batch.OrderBy(item => item.Image).ToArray();
                if (ordered.Select(item => item.Image).SequenceEqual(Enumerable.Range(1, count)))
                {
                    return ordered.Select(ToResult).ToArray();
                }
            }
        }
        catch (JsonException ex)
        {
            if (count != 1)
                throw new InvalidDataException("Vision OCR response has an invalid schema.", ex);
        }

        if (count == 1)
        {
            var cleaned = CleanOcrMarkdown(UnwrapMarkdownPreamble(raw));
            return [new OcrResult(cleaned, 0.70, "Unstructured Vision OCR response")];
        }
        throw new InvalidDataException("Vision OCR did not return one indexed result for every image.");
    }

    internal static string CleanOcrMarkdown(string? raw)
    {
        var text = TextNormalizer.Normalize(raw ?? string.Empty);
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        // Strip small-VLM conversational preambles while retaining actual transcribed prose.
        var changed = true;
        while (changed && text.Length > 0)
        {
            changed = false;
            text = text.TrimStart();
            if (TryStripLeadingInlinePrefix(ref text))
            {
                changed = true;
                continue;
            }

            var newline = text.IndexOf('\n');
            var firstLine = (newline >= 0 ? text[..newline] : text).Trim();
            if (IsVlmChatterLine(firstLine))
            {
                text = newline >= 0 ? text[(newline + 1)..] : string.Empty;
                changed = true;
            }
        }

        text = UnwrapMarkdownPreamble(text.Trim());
        text = text.Trim();
        if (string.IsNullOrWhiteSpace(text) || IsVlmRefusalText(text) || !text.Any(char.IsLetterOrDigit))
            return string.Empty;
        return text;
    }

    private static bool TryStripLeadingInlinePrefix(ref string text)
    {
        ReadOnlySpan<string> prefixes =
        [
            "Sure, here is the clean Markdown version of your request:",
            "Sure, here's the clean Markdown with the text properly formatted:",
            "Sure, here is the cleaned markdown:",
            "Sure, here is the clean markdown:",
            "Here is the cleaned markdown:",
            "Here is the clean markdown:",
            "- **cleaned markdown**",
            "**cleaned markdown**",
            "cleaned markdown:",
            "markdown:"
        ];
        foreach (var prefix in prefixes)
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                text = text[prefix.Length..];
                return true;
            }
        }
        return false;
    }

    private static bool IsVlmChatterLine(string line)
    {
        if (line.Length == 0) return true;
        if (line.Equals("markdown", StringComparison.OrdinalIgnoreCase)
            || line.Equals("cleaned markdown", StringComparison.OrdinalIgnoreCase))
            return true;
        return (line.StartsWith("sure, here", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("here is the clean", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("here's the clean", StringComparison.OrdinalIgnoreCase))
            && line.EndsWith(':');
    }

    private static bool IsVlmRefusalText(string text)
        => text.Contains("images provided are completely unreadable", StringComparison.OrdinalIgnoreCase)
            || text.Contains("image provided is completely unreadable", StringComparison.OrdinalIgnoreCase)
            || text.Contains("unable to transcribe the image", StringComparison.OrdinalIgnoreCase);

    private static string UnwrapMarkdownPreamble(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var trimmed = raw.Trim();
        var fenceStart = trimmed.IndexOf("```", StringComparison.Ordinal);
        if (fenceStart is >= 0 and < 140)
        {
            var headerEnd = trimmed.IndexOf('\n', fenceStart);
            var fenceClose = headerEnd > fenceStart ? trimmed.LastIndexOf("```", StringComparison.Ordinal) : -1;
            if (fenceClose > headerEnd)
            {
                var header = trimmed[fenceStart..headerEnd];
                if (header is "```" or "```markdown" or "```md" or "```text" or "```latex" or "```html")
                {
                    var inner = trimmed[(headerEnd + 1)..fenceClose].Trim();
                    if (!string.IsNullOrWhiteSpace(inner)) return inner;
                }
            }
        }
        return trimmed;
    }

    private async Task TryWriteCacheAsync(IOcrCacheStore cache, OcrCacheEntry entry, CancellationToken ct)
    {
        try
        {
            await cache.SetAsync(entry, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "OCR cache write failed ({FailureType}); continuing with OCR result.", ex.GetType().Name);
        }
    }

    private static OcrResult ToResult(OcrJsonPayload payload)
        => new(CleanOcrMarkdown(payload.Markdown), Math.Clamp(payload.Confidence ?? 0.85, 0, 1));

    private sealed record OcrJsonPayload(string? Markdown, double? Confidence, int Image);
}
