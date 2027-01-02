using System.Diagnostics;
using DocMind.Application.Abstractions;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Parsing;

public class PdfEngineReadiness(
    ILayoutDetector? detector,
    IOcrService ocr,
    IOptions<AiOptions> ai,
    IOptions<EmbeddingOptions>? embedding = null,
    IOptions<ProvidersOptions>? providers = null,
    ISystemSettingsProvider? settingsProvider = null,
    IOptions<IngestionOptions>? ingestion = null,
    bool workersEnabled = true)
{
    private volatile bool _rendererVerified;

    public virtual async ValueTask<string?> GetUnavailableReasonAsync(CancellationToken ct = default)
    {
        var settings = ai.Value;
        EffectiveOcrSettings? eff = null;
        if (settingsProvider is not null)
        {
            try
            {
                eff = await settingsProvider.GetCurrentAsync(ct);
            }
            catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException or TimeoutException)
            {
                // Fall back to static configuration when PostgreSQL is offline so /health/ready reports 503 cleanly.
                eff = null;
            }
        }
        var resolvedOcr = ResolvedChatSettings.ResolveOcr(
            settings,
            providers?.Value,
            eff?.OcrProvider,
            eff?.OcrModel);

        if (ocr is MockOcrService || resolvedOcr.IsMock
            || !new[] { "OpenAI", "Gemini", "Ollama" }.Contains(resolvedOcr.Provider, StringComparer.OrdinalIgnoreCase))
            return "A real Vision AI provider is not configured.";
        if (!IsValidHttpEndpoint(resolvedOcr.BaseUrl))
            return "The Vision AI endpoint is invalid.";

        var resolvedEmb = ResolvedEmbeddingSettings.Resolve(
            settings,
            embedding?.Value ?? new EmbeddingOptions(),
            providers?.Value,
            eff?.EmbeddingProvider,
            eff?.EmbeddingModel);
        if (!resolvedEmb.IsMock && string.IsNullOrWhiteSpace(resolvedEmb.ApiKey))
            return $"OpenAI Embedding:ApiKey is required when OCR runs with {resolvedOcr.Provider} and Embedding uses {resolvedEmb.Provider}.";
        if (!IsValidHttpEndpoint(resolvedEmb.BaseUrl))
            return "The Embedding endpoint is invalid.";
        if (!workersEnabled)
            return null;
        if (ingestion?.Value.IsFullPageMode != true)
        {
            if (detector is null) return "Layout detector is unavailable.";
            if (detector.UnavailableReason is { } reason) return reason;
        }
        return await IsRendererAvailableAsync(ct) ? null : "Poppler renderer pdftoppm is unavailable.";
    }

    private static bool IsValidHttpEndpoint(string? url)
        => string.IsNullOrWhiteSpace(url) || (Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0 && string.IsNullOrEmpty(uri.Fragment));

    private async ValueTask<bool> IsRendererAvailableAsync(CancellationToken ct)
    {
        if (_rendererVerified) return true;
        try
        {
            using var process = Process.Start(new ProcessStartInfo("pdftoppm", "-v")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            });
            if (process is null) return false;
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
                await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(1), timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                process.Kill(entireProcessTree: true);
                return false;
            }
            var ok = process.ExitCode == 0;
            if (ok) _rendererVerified = true;
            return ok;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }
}
