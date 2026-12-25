using System.Diagnostics;
using DocMind.Application.Abstractions;
using DocMind.Infrastructure.AI;
using DocMind.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DocMind.Infrastructure.Parsing;

public class PdfEngineReadiness(
    ILayoutDetector detector,
    IOcrService ocr,
    IOptions<AiOptions> ai,
    IOptions<EmbeddingOptions>? embedding = null)
{
    private readonly Lazy<bool> rendererAvailable = new(CheckRenderer);

    public virtual string? UnavailableReason
    {
        get
        {
            var settings = ai.Value;
            if (ocr is MockOcrService || string.IsNullOrWhiteSpace(settings.ApiKey)
                || string.IsNullOrWhiteSpace(settings.ChatModel)
                || !new[] { "OpenAI", "Gemini", "Ollama" }.Contains(settings.Provider, StringComparer.OrdinalIgnoreCase))
                return "A real Vision AI provider is not configured.";
            if (!IsValidHttpEndpoint(settings.BaseUrl))
                return "The Vision AI endpoint is invalid.";
            var resolvedEmb = ResolvedEmbeddingSettings.Resolve(settings, embedding?.Value ?? new EmbeddingOptions());
            if (!resolvedEmb.IsMock && string.IsNullOrWhiteSpace(resolvedEmb.ApiKey))
                return $"OpenAI Embedding:ApiKey is required when OCR runs with {settings.Provider} and Embedding uses {resolvedEmb.Provider}.";
            if (!IsValidHttpEndpoint(resolvedEmb.BaseUrl))
                return "The Embedding endpoint is invalid.";
            if (detector.UnavailableReason is { } reason) return reason;
            return rendererAvailable.Value ? null : "Poppler renderer pdftoppm is unavailable.";
        }
    }

    private static bool IsValidHttpEndpoint(string? url)
        => string.IsNullOrWhiteSpace(url) || (Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0 && string.IsNullOrEmpty(uri.Fragment));

    private static bool CheckRenderer()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("pdftoppm", "-v")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            });
            if (process is null) return false;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(3000))
            {
                process.Kill(entireProcessTree: true);
                return false;
            }
            return process.ExitCode == 0 && Task.WhenAll(stdout, stderr).Wait(1000);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }
}
