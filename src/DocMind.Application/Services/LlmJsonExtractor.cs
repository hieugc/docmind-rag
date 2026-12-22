using System.Text.Json;
using System.Text.RegularExpressions;

namespace DocMind.Application.Services;

internal static partial class LlmJsonExtractor
{
    private const int MaxJsonDepth = 64;

    internal static string? TryExtractObject(string? raw) => TryExtract(raw, '{');

    internal static string? TryExtractArray(string? raw) => TryExtract(raw, '[');

    private static string? TryExtract(string? raw, char expectedRoot)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        foreach (Match fence in JsonFence().Matches(raw))
        {
            var payload = fence.Groups[1];
            var fenced = FindPayload(raw.AsMemory(payload.Index, payload.Length), expectedRoot);
            if (fenced is not null) return fenced;
        }

        return FindPayload(raw.AsMemory(), expectedRoot);
    }

    private static string? FindPayload(ReadOnlyMemory<char> text, char expectedRoot)
    {
        var remaining = text.Span;
        var offset = 0;
        while (offset < remaining.Length)
        {
            var opener = remaining[offset..].IndexOfAny('{', '[');
            if (opener < 0) break;

            offset += opener;
            var root = remaining[offset];
            var first = remaining[(offset + 1)..].TrimStart();
            if (first.IsEmpty) break;
            if (!CanStartPayload(root, first[0]))
            {
                offset++;
                continue;
            }

            var length = ReadBalancedValue(remaining[offset..], out var balanced);
            if (balanced && root == expectedRoot)
            {
                var candidate = text.Slice(offset, length);
                try
                {
                    using var value = JsonDocument.Parse(candidate, new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
                    return candidate.ToString();
                }
                catch (JsonException)
                {
                    // Continue after the entire candidate so a nested value cannot replace an invalid root.
                }
            }

            offset += length;
        }

        return null;
    }

    private static bool CanStartPayload(char root, char first) => root == '{'
        ? first is '"' or '}'
        : first is '"' or '[' or '{' or ']' or '-' or 't' or 'f' or 'n' or (>= '0' and <= '9');

    private static int ReadBalancedValue(ReadOnlySpan<char> text, out bool balanced)
    {
        Span<char> closers = stackalloc char[MaxJsonDepth];
        var depth = 0;
        var quoted = false;
        balanced = false;
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (quoted)
            {
                if (character == '\\') index++;
                else if (character == '"') quoted = false;
                continue;
            }

            switch (character)
            {
                case '"':
                    quoted = true;
                    break;
                case '{' or '[':
                    if (depth == closers.Length) return text.Length;
                    closers[depth++] = character == '{' ? '}' : ']';
                    break;
                case '}' or ']':
                    if (character != closers[--depth]) return index + 1;
                    if (depth != 0) break;
                    balanced = true;
                    return index + 1;
            }
        }

        return text.Length;
    }

    [GeneratedRegex(@"^[ \t]*```[ \t]*(?:json)?[ \t]*\r?\n([\s\S]*?)^[ \t]*```[ \t]*\r?$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex JsonFence();
}
