using System.Text.Json;
using DocMind.Application.Abstractions;

namespace DocMind.Application.Services;

public sealed class PdfStageProgressTracker
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private readonly object _sync = new();

    private string _renderStatus = "Pending";
    private int _renderCompleted;
    private int _renderTotal;
    private int _renderCached;
    private long _renderDurationMs;
    private string? _renderError;

    private string _layoutStatus = "Pending";
    private int _layoutCompleted;
    private int _layoutTotal;
    private int _layoutCached;
    private long _layoutDurationMs;
    private string? _layoutError;

    private string _ocrStatus = "Pending";
    private int _ocrCompleted;
    private int _ocrTotal;
    private int _ocrCached;
    private long _ocrDurationMs;
    private string? _ocrError;

    private string _embedStatus = "Pending";
    private int _embedCompleted;
    private int _embedTotal;
    private int _embedCached;
    private long _embedDurationMs;
    private string? _embedError;

    private IngestionStage _activeStage = IngestionStage.Render;

    public PdfStageProgressTracker(int totalPages = 0)
    {
        if (totalPages > 0)
        {
            _renderTotal = totalPages;
            _layoutTotal = totalPages;
            _ocrTotal = totalPages;
        }
    }

    public void InitializeTotalPages(int totalPages)
    {
        lock (_sync)
        {
            _renderTotal = totalPages;
            _layoutTotal = totalPages;
            _ocrTotal = totalPages;
        }
    }

    public void SetActive(IngestionStage stage)
    {
        lock (_sync)
        {
            _activeStage = stage;
            switch (stage)
            {
                case IngestionStage.Render when _renderStatus == "Pending": _renderStatus = "Processing"; break;
                case IngestionStage.Layout when _layoutStatus == "Pending": _layoutStatus = "Processing"; break;
                case IngestionStage.Ocr when _ocrStatus == "Pending": _ocrStatus = "Processing"; break;
                case IngestionStage.Embed when _embedStatus == "Pending": _embedStatus = "Processing"; break;
            }
        }
    }

    public void RecordPage(IngestionStage stage, bool cached, long durationMs)
    {
        lock (_sync)
        {
            _activeStage = stage;
            switch (stage)
            {
                case IngestionStage.Render:
                    _renderStatus = "Processing";
                    _renderCompleted++;
                    if (cached) _renderCached++;
                    _renderDurationMs += Math.Max(0, durationMs);
                    if (_renderTotal > 0 && _renderCompleted >= _renderTotal) _renderStatus = "Ready";
                    break;
                case IngestionStage.Layout:
                    _layoutStatus = "Processing";
                    _layoutCompleted++;
                    if (cached) _layoutCached++;
                    _layoutDurationMs += Math.Max(0, durationMs);
                    if (_layoutTotal > 0 && _layoutCompleted >= _layoutTotal) _layoutStatus = "Ready";
                    break;
                case IngestionStage.Ocr:
                    _ocrStatus = "Processing";
                    _ocrCompleted++;
                    if (cached) _ocrCached++;
                    _ocrDurationMs += Math.Max(0, durationMs);
                    if (_ocrTotal > 0 && _ocrCompleted >= _ocrTotal) _ocrStatus = "Ready";
                    break;
            }
        }
    }

    public void MarkStageSkipped(IngestionStage stage, int totalCount = 0)
    {
        lock (_sync)
        {
            switch (stage)
            {
                case IngestionStage.Render:
                    _renderStatus = "Skipped";
                    _renderCompleted = 0;
                    _renderTotal = totalCount;
                    break;
                case IngestionStage.Layout:
                    _layoutStatus = "Skipped";
                    _layoutCompleted = 0;
                    _layoutTotal = totalCount;
                    break;
                case IngestionStage.Ocr:
                    _ocrStatus = "Skipped";
                    _ocrCompleted = 0;
                    _ocrTotal = totalCount;
                    break;
                case IngestionStage.Embed:
                    _embedStatus = "Skipped";
                    _embedCompleted = 0;
                    _embedTotal = totalCount;
                    break;
            }
        }
    }

    public void MarkStageSkippedReady(IngestionStage stage, int count, int cachedCount = 0, long durationMs = 0)
    {
        lock (_sync)
        {
            switch (stage)
            {
                case IngestionStage.Render:
                    _renderStatus = "Ready";
                    _renderCompleted = count;
                    _renderTotal = count;
                    _renderCached = cachedCount;
                    _renderDurationMs = durationMs;
                    break;
                case IngestionStage.Layout:
                    _layoutStatus = "Ready";
                    _layoutCompleted = count;
                    _layoutTotal = count;
                    _layoutCached = cachedCount;
                    _layoutDurationMs = durationMs;
                    break;
                case IngestionStage.Ocr:
                    _ocrStatus = "Ready";
                    _ocrCompleted = count;
                    _ocrTotal = count;
                    _ocrCached = cachedCount;
                    _ocrDurationMs = durationMs;
                    break;
                case IngestionStage.Embed:
                    _embedStatus = "Ready";
                    _embedCompleted = count;
                    _embedTotal = count;
                    _embedCached = cachedCount;
                    _embedDurationMs = durationMs;
                    break;
            }
        }
    }

    public void UpdateEmbed(string status, int completed, int total, int cached, long durationMs, string? error = null)
    {
        lock (_sync)
        {
            _activeStage = IngestionStage.Embed;
            _embedStatus = status;
            _embedCompleted = completed;
            _embedTotal = total;
            _embedCached = cached;
            _embedDurationMs = durationMs;
            _embedError = error;
        }
    }

    public void MarkFailed(IngestionStage stage, string error)
    {
        lock (_sync)
        {
            _activeStage = stage;
            switch (stage)
            {
                case IngestionStage.Render: _renderStatus = "Failed"; _renderError = error; break;
                case IngestionStage.Layout: _layoutStatus = "Failed"; _layoutError = error; break;
                case IngestionStage.Ocr: _ocrStatus = "Failed"; _ocrError = error; break;
                case IngestionStage.Embed: _embedStatus = "Failed"; _embedError = error; break;
            }
        }
    }

    public (string CurrentStage, PdfStageSummary Summary, string Json) Snapshot()
    {
        lock (_sync)
        {
            var summary = new PdfStageSummary(
                new PdfStageMetric(_renderStatus, _renderCompleted, _renderTotal, _renderCached, _renderDurationMs, _renderError),
                new PdfStageMetric(_layoutStatus, _layoutCompleted, _layoutTotal, _layoutCached, _layoutDurationMs, _layoutError),
                new PdfStageMetric(_ocrStatus, _ocrCompleted, _ocrTotal, _ocrCached, _ocrDurationMs, _ocrError),
                new PdfStageMetric(_embedStatus, _embedCompleted, _embedTotal, _embedCached, _embedDurationMs, _embedError));
            return (_activeStage.ToDisplayName(), summary, JsonSerializer.Serialize(summary, JsonOpts));
        }
    }

    public static PdfStageSummary? Parse(string? json)
        => string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<PdfStageSummary>(json, JsonOpts);

    public static string? MarkSummaryFailedJson(string? json, string? currentStage, string error)
    {
        var summary = Parse(json);
        if (summary is null) return null;
        var stage = IngestionStageExtensions.TryParseWire(currentStage, out var parsed) ? parsed : IngestionStage.Render;
        var updated = stage switch
        {
            IngestionStage.Render => summary with { Render = summary.Render with { Status = "Failed", Error = error } },
            IngestionStage.Layout => summary with { Layout = summary.Layout with { Status = "Failed", Error = error } },
            IngestionStage.Ocr => summary with { Ocr = summary.Ocr with { Status = "Failed", Error = error } },
            IngestionStage.Embed => summary with { Embed = summary.Embed with { Status = "Failed", Error = error } },
            _ => summary
        };
        return JsonSerializer.Serialize(updated, JsonOpts);
    }
}

public sealed class PdfStageRunContext(
    Guid tenantId,
    Guid documentId,
    string contentHash,
    IngestionStage startStage,
    IPdfStageStore? stageStore,
    PdfStageProgressTracker tracker,
    Func<IngestionStage, PdfStageSummary, string, PageProgress?, CancellationToken, Task>? reportAsync = null)
{
    private readonly SemaphoreSlim _reportGate = new(1, 1);
    public Guid TenantId { get; } = tenantId;
    public Guid DocumentId { get; } = documentId;
    public string ContentHash { get; } = contentHash;
    public IngestionStage StartStage { get; } = startStage;
    public IPdfStageStore? StageStore { get; } = stageStore;
    public PdfStageProgressTracker Tracker { get; } = tracker;
    public string? ResolvedStage3ConfigHash { get; set; }

    public async Task ReportAsync(PageProgress? pageProgress, CancellationToken ct)
    {
        if (reportAsync is null) return;
        await _reportGate.WaitAsync(ct);
        try
        {
            var (currentStage, summary, json) = Tracker.Snapshot();
            var active = IngestionStageExtensions.TryParseWire(currentStage, out var parsed) ? parsed : IngestionStage.Render;
            await reportAsync(active, summary, json, pageProgress, ct);
        }
        finally
        {
            _reportGate.Release();
        }
    }
}
