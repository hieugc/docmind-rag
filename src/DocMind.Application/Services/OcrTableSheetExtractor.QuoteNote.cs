using System.Text.RegularExpressions;

namespace DocMind.Application.Services;

public static partial class OcrTableSheetExtractor
{
    private sealed record QuoteNote(string WithoutFooter, string Currency, string Unit, string Vat, string Scale,
        Dictionary<string, string?> Exceptions);

    private static QuoteNote? ReadQuoteNote(string html)
    {
        var captions = QuoteCaption().Matches(html);
        if (captions.Count != 1) return null;
        var metadata = CleanHtmlCell(captions[0].Groups[1].Value).Split(';', StringSplitOptions.TrimEntries);
        string? PriceField(string name)
        {
            var fields = metadata.Where(field => field.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase)).ToArray();
            return fields.Length == 1 ? fields[0][(name.Length + 1)..].Trim() : null;
        }

        var currency = QuoteCurrencyConversion.NormalizeCurrency(PriceField("Currency"));
        var unit = PriceField("Unit")?.ToLowerInvariant();
        var vat = ParseVat(PriceField("VAT Basis"));
        var scale = PriceField("Scale") ?? PriceField("Đơn vị")?.ToLowerInvariant() switch
        {
            "đồng" or "vnd" => "1",
            "nghìn đồng" or "ngàn đồng" => "1000",
            "triệu đồng" => "1000000",
            _ => null
        };
        if (currency is null || unit is not ("item" or "box" or "m" or "kg") || vat is null
            || scale is not ("1" or "1000" or "1000000") || !HasQuoteHeader(html))
            return null;

        var exceptions = new Dictionary<string, string?>(StringComparer.Ordinal);
        var footers = QuoteFooter().Matches(html);
        if (footers.Count > 1) return null;
        if (footers.Count == 1)
        {
            var footer = footers[0];
            var footerRows = HtmlRowRegex().Matches(footer.Groups[1].Value);
            if (footerRows.Count == 0) return null;
            foreach (Match row in footerRows)
            {
                var cells = HtmlCellRegex().Matches(row.Groups[1].Value);
                if (cells.Count != 1) return null;
                var match = VatFootnote().Match(CleanHtmlCell(cells[0].Groups[2].Value));
                var footnoteVat = match.Success ? ParseVat(match.Groups["vat"].Value) : null;
                if (footnoteVat is null) return null;
                if (!exceptions.TryAdd(match.Groups["mark"].Value, footnoteVat))
                    exceptions[match.Groups["mark"].Value] = null;
            }
            html = html.Remove(footer.Index, footer.Length);
        }
        return new(html, currency, unit, vat, scale, exceptions);
    }

    private static bool HasQuoteHeader(string html)
    {
        var first = HtmlRowRegex().Match(html);
        if (!first.Success) return false;
        var names = HtmlCellRegex().Matches(first.Groups[1].Value)
            .Select(cell => CleanHtmlCell(cell.Groups[2].Value).ToLowerInvariant()).ToArray();
        return names.Count(name => name is "price" or "unit price" or "đơn giá") == 1
            && names.Any(name => name is "sku" or "product code" or "mã hàng")
            && !names.Any(name => name is "currency" or "unit" or "vat basis" or "scale"
                or "tiền tệ" or "đơn vị" or "đơn vị tính" or "cơ sở thuế" or "hệ số");
    }

    private static void BindQuoteNote(List<string[]> rows, QuoteNote note)
    {
        if (rows.Count < 2 || rows.Any(row => row.Length != rows[0].Length)) return;
        var price = Array.FindIndex(rows[0], name => name.ToLowerInvariant() is "price" or "unit price" or "đơn giá");
        if (price < 0) return;
        rows[0] = [.. rows[0], "Currency", "Unit", "VAT Basis", "Scale"];
        for (var i = 1; i < rows.Count; i++)
        {
            var vat = note.Vat;
            var marker = PriceFootnote().Match(rows[i][price]);
            if (marker.Success)
            {
                if (note.Exceptions.TryGetValue(marker.Groups["mark"].Value, out var exception) && exception is not null)
                {
                    vat = exception;
                    rows[i][price] = rows[i][price][..marker.Index].TrimEnd();
                }
                else
                {
                    vat = "";
                }
            }
            rows[i] = [.. rows[i], note.Currency, note.Unit, vat, note.Scale];
        }
    }

    private static string? ParseVat(string? value) => value?.ToLowerInvariant() is "inclusive" or "exclusive"
        ? value.ToLowerInvariant() : null;

    [GeneratedRegex(@"<caption\b[^>]*>([\s\S]*?)</caption\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuoteCaption();

    [GeneratedRegex(@"<tfoot\b[^>]*>([\s\S]*?)</tfoot\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuoteFooter();

    [GeneratedRegex(@"^(?<mark>\*{1,3}|†|‡)\s*VAT Basis:\s*(?<vat>inclusive|exclusive)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VatFootnote();

    [GeneratedRegex(@"(?<mark>\*{1,3}|†|‡)$", RegexOptions.CultureInvariant)]
    private static partial Regex PriceFootnote();
}
