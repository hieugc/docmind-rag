using System.Globalization;
using System.Text;

namespace DocMind.Infrastructure.Parsing;

public enum LegacyVietnameseFont
{
    None = 0,
    Tcvn3 = 1,
    Tcvn3Upper = 2,
    Vni = 3
}

/// <summary>
/// Font-aware converter for legacy Vietnamese encodings (TCVN3 / ABC .Vn* fonts and VNI-Windows VNI-* fonts)
/// into Unicode NFC. Must ONLY be called when document metadata declares a legacy Vietnamese font so Unicode,
/// French, English, and technical symbols (© ® µ ×) have zero false positives.
/// </summary>
public static class LegacyVietnameseEncoding
{
    private static readonly CultureInfo ViCulture = CultureInfo.GetCultureInfo("vi-VN");

    private static readonly Dictionary<char, char> Tcvn3Map = new()
    {
        ['\u00A1'] = 'Ă', ['\u00A2'] = 'Â', ['\u00A3'] = 'Ê', ['\u00A4'] = 'Ô', ['\u00A5'] = 'Ơ', ['\u00A6'] = 'Ư', ['\u00A7'] = 'Đ',
        ['\u00A8'] = 'ă', ['\u00A9'] = 'â', ['\u00AA'] = 'ê', ['\u00AB'] = 'ô', ['\u00AC'] = 'ơ', ['\u00AD'] = 'ư', ['\u00AE'] = 'đ',
        ['\u00B5'] = 'à', ['\u00B6'] = 'ả', ['\u00B7'] = 'ã', ['\u00B8'] = 'á', ['\u00B9'] = 'ạ',
        ['\u00BB'] = 'ằ', ['\u00BC'] = 'ẳ', ['\u00BD'] = 'ẵ', ['\u00BE'] = 'ắ', ['\u00C6'] = 'ặ',
        ['\u00C7'] = 'ầ', ['\u00C8'] = 'ẩ', ['\u00C9'] = 'ẫ', ['\u00CA'] = 'ấ', ['\u00CB'] = 'ậ',
        ['\u00CC'] = 'è', ['\u00CE'] = 'ẻ', ['\u00CF'] = 'ẽ', ['\u00D0'] = 'é', ['\u00D1'] = 'ẹ',
        ['\u00D2'] = 'ề', ['\u00D3'] = 'ể', ['\u00D4'] = 'ễ', ['\u00D5'] = 'ế', ['\u00D6'] = 'ệ',
        ['\u00D7'] = 'ì', ['\u00D8'] = 'ỉ', ['\u00DC'] = 'ĩ', ['\u00DD'] = 'í', ['\u00DE'] = 'ị',
        ['\u00DF'] = 'ò', ['\u00E1'] = 'ỏ', ['\u00E2'] = 'õ', ['\u00E3'] = 'ó', ['\u00E4'] = 'ọ',
        ['\u00E5'] = 'ồ', ['\u00E6'] = 'ổ', ['\u00E7'] = 'ỗ', ['\u00E8'] = 'ố', ['\u00E9'] = 'ộ',
        ['\u00EA'] = 'ờ', ['\u00EB'] = 'ở', ['\u00EC'] = 'ỡ', ['\u00ED'] = 'ớ', ['\u00EE'] = 'ợ',
        ['\u00EF'] = 'ù', ['\u00F1'] = 'ủ', ['\u00F2'] = 'ũ', ['\u00F3'] = 'ú', ['\u00F4'] = 'ụ',
        ['\u00F5'] = 'ừ', ['\u00F6'] = 'ử', ['\u00F7'] = 'ữ', ['\u00F8'] = 'ứ', ['\u00F9'] = 'ự',
        ['\u00FA'] = 'ỳ', ['\u00FB'] = 'ỷ', ['\u00FC'] = 'ỹ', ['\u00FD'] = 'ý', ['\u00FE'] = 'ỵ'
    };

    private static readonly Dictionary<string, char> VniDigraphMap = new(StringComparer.Ordinal)
    {
        ["aù"] = 'á', ["aø"] = 'à', ["aû"] = 'ả', ["aõ"] = 'ã', ["aï"] = 'ạ',
        ["aâ"] = 'â', ["aá"] = 'ấ', ["aà"] = 'ầ', ["aå"] = 'ẩ', ["aã"] = 'ẫ', ["aä"] = 'ậ',
        ["aê"] = 'ă', ["aé"] = 'ắ', ["aè"] = 'ằ', ["aú"] = 'ẳ', ["aü"] = 'ẵ', ["aë"] = 'ặ',
        ["AÙ"] = 'Á', ["AØ"] = 'À', ["AÛ"] = 'Ả', ["AÕ"] = 'Ã', ["AÏ"] = 'Ạ',
        ["AÂ"] = 'Â', ["AÁ"] = 'Ấ', ["AÀ"] = 'Ầ', ["AÅ"] = 'Ẩ', ["AÃ"] = 'Ẫ', ["AÄ"] = 'Ậ',
        ["AÊ"] = 'Ă', ["AÉ"] = 'Ắ', ["AÈ"] = 'Ằ', ["AÚ"] = 'Ẳ', ["AÜ"] = 'Ẵ', ["AË"] = 'Ặ',
        ["eù"] = 'é', ["eø"] = 'è', ["eû"] = 'ẻ', ["eõ"] = 'ẽ', ["eï"] = 'ẹ',
        ["eâ"] = 'ê', ["eá"] = 'ế', ["eà"] = 'ề', ["eå"] = 'ể', ["eã"] = 'ễ', ["eä"] = 'ệ',
        ["EÙ"] = 'É', ["EØ"] = 'È', ["EÛ"] = 'Ẻ', ["EÕ"] = 'Ẽ', ["EÏ"] = 'Ẹ',
        ["EÂ"] = 'Ê', ["EÁ"] = 'Ế', ["EÀ"] = 'Ề', ["EÅ"] = 'Ể', ["EÃ"] = 'Ễ', ["EÄ"] = 'Ệ',
        ["où"] = 'ó', ["oø"] = 'ò', ["oû"] = 'ỏ', ["oõ"] = 'õ', ["oï"] = 'ọ',
        ["oâ"] = 'ô', ["oá"] = 'ố', ["oà"] = 'ồ', ["oå"] = 'ổ', ["oã"] = 'ỗ', ["oä"] = 'ộ',
        ["ôù"] = 'ớ', ["ôø"] = 'ờ', ["ôû"] = 'ở', ["ôõ"] = 'ỡ', ["ôï"] = 'ợ',
        ["OÙ"] = 'Ó', ["OØ"] = 'Ò', ["OÛ"] = 'Ỏ', ["OÕ"] = 'Õ', ["OÏ"] = 'Ọ',
        ["OÂ"] = 'Ô', ["OÁ"] = 'Ố', ["OÀ"] = 'Ồ', ["OÅ"] = 'Ổ', ["OÃ"] = 'Ỗ', ["OÄ"] = 'Ộ',
        ["ÔÙ"] = 'Ớ', ["ÔØ"] = 'Ờ', ["ÔÛ"] = 'Ở', ["ÔÕ"] = 'Ỡ', ["ÔÏ"] = 'Ợ',
        ["uù"] = 'ú', ["uø"] = 'ù', ["uû"] = 'ủ', ["uõ"] = 'ũ', ["uï"] = 'ụ',
        ["öù"] = 'ứ', ["öø"] = 'ừ', ["öû"] = 'ử', ["öõ"] = 'ữ', ["öï"] = 'ự',
        ["UÙ"] = 'Ú', ["UØ"] = 'Ù', ["UÛ"] = 'Ủ', ["UÕ"] = 'Ũ', ["UÏ"] = 'Ụ',
        ["ÖÙ"] = 'Ứ', ["ÖØ"] = 'Ừ', ["ÖÛ"] = 'Ử', ["ÖÕ"] = 'Ữ', ["ÖÏ"] = 'Ự',
        ["yù"] = 'ý', ["yø"] = 'ỳ', ["yû"] = 'ỷ', ["yõ"] = 'ỹ', ["yï"] = 'ỵ',
        ["YÙ"] = 'Ý', ["YØ"] = 'Ỳ', ["YÛ"] = 'Ỷ', ["YÕ"] = 'Ỹ', ["YÏ"] = 'Ỵ'
    };

    private static readonly Dictionary<char, char> VniSingleMap = new()
    {
        ['ñ'] = 'đ', ['Ñ'] = 'Đ',
        ['ô'] = 'ơ', ['Ô'] = 'Ơ',
        ['ö'] = 'ư', ['Ö'] = 'Ư',
        ['í'] = 'í', ['ì'] = 'ì', ['æ'] = 'ỉ', ['ó'] = 'ĩ', ['ò'] = 'ị',
        ['Í'] = 'Í', ['Ì'] = 'Ì', ['Æ'] = 'Ỉ', ['Ó'] = 'Ĩ', ['Ò'] = 'Ị',
        ['î'] = 'ỵ', ['Î'] = 'Ỵ'
    };

    public static LegacyVietnameseFont DetectFont(string? fontName)
    {
        if (string.IsNullOrWhiteSpace(fontName))
            return LegacyVietnameseFont.None;
        var trimmed = fontName.Trim();

        if (trimmed.StartsWith(".Vn", StringComparison.OrdinalIgnoreCase))
        {
            // All-caps TCVN3 display fonts end with 'H' (e.g. .VnTimeH, .VnArialH, .VnAvantH).
            var isUpperFont = trimmed.Length >= 4 && trimmed.EndsWith('H');
            return isUpperFont ? LegacyVietnameseFont.Tcvn3Upper : LegacyVietnameseFont.Tcvn3;
        }
        if (trimmed.Equals("VNTime", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("VNArial", StringComparison.OrdinalIgnoreCase))
        {
            return LegacyVietnameseFont.Tcvn3;
        }
        if (trimmed.StartsWith("VNI-", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("VNI ", StringComparison.OrdinalIgnoreCase))
        {
            return LegacyVietnameseFont.Vni;
        }

        return LegacyVietnameseFont.None;
    }

    public static string ConvertToUnicode(string text, LegacyVietnameseFont font)
    {
        if (font == LegacyVietnameseFont.None || string.IsNullOrEmpty(text))
            return text;

        return font switch
        {
            LegacyVietnameseFont.Tcvn3 => ConvertTcvn3(text, upper: false),
            LegacyVietnameseFont.Tcvn3Upper => ConvertTcvn3(text, upper: true),
            LegacyVietnameseFont.Vni => ConvertVni(text),
            _ => text
        };
    }

    private static string ConvertTcvn3(string text, bool upper)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            sb.Append(Tcvn3Map.TryGetValue(ch, out var mapped) ? mapped : ch);
        }
        var result = sb.ToString().Normalize(NormalizationForm.FormC);
        return upper ? result.ToUpper(ViCulture) : result;
    }

    private static string ConvertVni(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (i + 1 < text.Length)
            {
                var pair = text.Substring(i, 2);
                if (VniDigraphMap.TryGetValue(pair, out var digraph))
                {
                    sb.Append(digraph);
                    i++;
                    continue;
                }
            }

            var ch = text[i];
            sb.Append(VniSingleMap.TryGetValue(ch, out var single) ? single : ch);
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }
}
