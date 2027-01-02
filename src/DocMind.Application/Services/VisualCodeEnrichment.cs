using System.Text;
using DocMind.Application.Abstractions;

namespace DocMind.Application.Services;

/// <summary>
/// Sanitizes deterministic CPU-decoded QR/barcode payloads and appends only codes that Vision OCR
/// omitted from page text, bounded in count and length to prevent payload injection or bloat.
/// </summary>
public static class VisualCodeEnrichment
{
    public const int MaxValueLength = 256;
    public const int MaxCodesPerPage = 12;

    public static IReadOnlyList<ExtractedVisualCode> Sanitize(IReadOnlyList<ExtractedVisualCode>? raw)
    {
        if (raw is null || raw.Count == 0)
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var clean = new List<ExtractedVisualCode>();
        foreach (var item in raw)
        {
            if (clean.Count >= MaxCodesPerPage) break;
            var format = CleanSingleLine(item.Format, 32);
            var value = CleanSingleLine(item.Value, MaxValueLength);
            if (string.IsNullOrEmpty(format) || string.IsNullOrEmpty(value))
                continue;
            var dedupKey = $"{format}|{value}";
            if (seen.Add(dedupKey))
                clean.Add(new ExtractedVisualCode(format, value));
        }
        return clean;
    }

    public static IReadOnlyList<ExtractedVisualCode> FilterMissing(
        string? existingText,
        IReadOnlyList<ExtractedVisualCode>? codes)
    {
        var sanitized = Sanitize(codes);
        if (sanitized.Count == 0)
            return [];
        if (string.IsNullOrWhiteSpace(existingText))
            return sanitized;

        var compactText = StripSeparators(existingText);
        var missing = new List<ExtractedVisualCode>();
        foreach (var code in sanitized)
        {
            if (existingText.Contains(code.Value, StringComparison.OrdinalIgnoreCase))
                continue;
            var compactCode = StripSeparators(code.Value);
            if (compactCode.Length >= 6 && compactText.Contains(compactCode, StringComparison.OrdinalIgnoreCase))
                continue;
            missing.Add(code);
        }
        return missing;
    }

    public static string? FormatBlock(IReadOnlyList<ExtractedVisualCode>? codes)
    {
        var sanitized = Sanitize(codes);
        if (sanitized.Count == 0)
            return null;
        var sb = new StringBuilder("[Detected Visual Codes]");
        foreach (var code in sanitized)
            sb.Append('\n').Append("- ").Append(code.Format).Append(": ").Append(code.Value);
        return sb.ToString();
    }

    public static string AppendMissingCodes(string? ocrText, IReadOnlyList<ExtractedVisualCode>? codes)
    {
        var missing = FilterMissing(ocrText, codes);
        var block = FormatBlock(missing);
        if (block is null)
            return ocrText ?? string.Empty;
        return string.IsNullOrWhiteSpace(ocrText)
            ? block
            : $"{ocrText.TrimEnd()}\n\n{block}";
    }

    private static string CleanSingleLine(string? input, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;
        var normalized = TextNormalizer.Normalize(input);
        var sb = new StringBuilder(Math.Min(normalized.Length, maxLen));
        foreach (var ch in normalized)
        {
            if (char.IsControl(ch))
            {
                if (ch is '\r' or '\n' or '\t' && sb.Length > 0 && sb[^1] != ' ')
                    sb.Append(' ');
                continue;
            }
            sb.Append(ch);
            if (sb.Length >= maxLen)
                break;
        }
        return sb.ToString().Trim();
    }

    private static string StripSeparators(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(ch);
        }
        return sb.ToString();
    }
}
