using System.Text.RegularExpressions;
using DocMind.Domain.Entities;

namespace DocMind.Application.Services;

/// <summary>
/// Extracts structured retrieval entity links (SKU, Vendor, Contract) strictly from source document chunks
/// while preserving distinct vendor/source identities without merging uncorroborated aliases (V4 N6).
/// </summary>
public static partial class DocumentEntityExtractor
{
    public static IReadOnlyList<DocumentEntityLink> Extract(KnowledgeDocument document)
    {
        if (document.Chunks.Count == 0)
            return [];

        var documentVendor = DetectDocumentVendor(document.Chunks);
        var links = new List<DocumentEntityLink>();
        var seen = new HashSet<(Guid ChunkId, DocumentEntityType Type, string Key)>();

        foreach (var chunk in document.Chunks)
        {
            if (string.IsNullOrWhiteSpace(chunk.Content)) continue;

            var chunkVendor = DetectVendorInText(chunk.Content) ?? documentVendor;
            var sectionPath = DocumentTreeBuilder.Truncate(chunk.SectionTitle ?? "", 320);

            foreach (Match match in ExplicitSkuRegex().Matches(chunk.Content))
                AddLink(chunk, DocumentEntityType.Sku, match.Groups[1].Value, chunkVendor, sectionPath);

            foreach (Match match in CodeTokenSkuRegex().Matches(chunk.Content))
            {
                var raw = match.Value;
                if (IsContractCode(raw)) continue;
                AddLink(chunk, DocumentEntityType.Sku, raw, chunkVendor, sectionPath);
            }

            foreach (Match match in ExplicitVendorRegex().Matches(chunk.Content))
                AddLink(chunk, DocumentEntityType.Vendor, match.Groups[1].Value, null, sectionPath);

            foreach (Match match in ExplicitContractRegex().Matches(chunk.Content))
                AddLink(chunk, DocumentEntityType.Contract, match.Groups[1].Value, chunkVendor, sectionPath);
        }

        return links;

        void AddLink(DocumentChunk chunk, DocumentEntityType type, string rawValue, string? vendorHint, string? sectionPath)
        {
            var display = CleanValue(rawValue);
            if (display.Length < 2) return;
            var normalized = NormalizeKey(type, display);
            if (normalized.Length < 2) return;
            if (!seen.Add((chunk.Id, type, normalized))) return;

            links.Add(new DocumentEntityLink
            {
                TenantId = document.TenantId,
                NotebookId = document.NotebookId,
                DocumentId = document.Id,
                DocumentVersion = document.Version,
                ChunkId = chunk.Id,
                NodeId = chunk.NodeId,
                EntityType = type,
                NormalizedKey = DocumentTreeBuilder.Truncate(normalized, 160),
                DisplayValue = DocumentTreeBuilder.Truncate(display, 256),
                VendorHint = string.IsNullOrWhiteSpace(vendorHint) ? null : DocumentTreeBuilder.Truncate(vendorHint, 160),
                PageNumber = chunk.PageNumber,
                SectionPath = string.IsNullOrWhiteSpace(sectionPath) ? null : sectionPath
            });
        }
    }

    public static string NormalizeKey(DocumentEntityType type, string value)
    {
        var cleaned = CleanValue(value);
        return type == DocumentEntityType.Vendor
            ? string.Join(' ', AccentInsensitiveText.Terms(cleaned)).ToUpperInvariant()
            : cleaned.ToUpperInvariant();
    }

    private static string? DetectDocumentVendor(IReadOnlyList<DocumentChunk> chunks)
    {
        foreach (var chunk in chunks.Take(5))
        {
            var found = DetectVendorInText(chunk.Content);
            if (!string.IsNullOrWhiteSpace(found))
                return found;
        }
        return null;
    }

    private static string? DetectVendorInText(string text)
    {
        var match = ExplicitVendorRegex().Match(text);
        return match.Success ? CleanValue(match.Groups[1].Value) : null;
    }

    private static bool IsContractCode(string code)
        => code.StartsWith("HD-", StringComparison.OrdinalIgnoreCase)
            || code.StartsWith("PL-", StringComparison.OrdinalIgnoreCase)
            || code.StartsWith("AD-", StringComparison.OrdinalIgnoreCase)
            || code.StartsWith("CTR-", StringComparison.OrdinalIgnoreCase);

    private static string CleanValue(string raw)
        => MultiSpaceRegex().Replace(raw.Trim().Trim('.', ',', ';', ':', '|', ')', '(', '[', ']'), " ");

    [GeneratedRegex(@"(?:SKU|Ma\s*hang|Mã\s*hàng|Part\s*No\.?|Item\s*Code)\s*[:#\-]\s*([A-Za-z0-9][A-Za-z0-9._\-/]{2,40})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitSkuRegex();

    [GeneratedRegex(@"\b[A-Z]{2,8}(?:-[A-Z0-9]{2,8}){1,3}\b", RegexOptions.CultureInvariant)]
    private static partial Regex CodeTokenSkuRegex();

    [GeneratedRegex(@"(?:Vendor|Supplier|Nh[aà]\s*cung\s*c[aấ]p|B[eê]n\s*b[aá]n)\s*[:\-]\s*([^\n|;]{2,100})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitVendorRegex();

    [GeneratedRegex(@"(?:Contract|H[oợ]p\s*[dđ][oồ]ng(?:\s*s[oố])?|Ph[uụ]\s*l[uụ]c(?:\s*s[oố])?)\s*[:#\-]?\s*([A-Za-z]{1,6}[-_/]\d{2,4}(?:[-_/][A-Za-z0-9]{1,8})?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitContractRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex MultiSpaceRegex();
}
