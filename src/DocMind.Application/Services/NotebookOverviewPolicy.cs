using System.Text.RegularExpressions;
using DocMind.Application.Abstractions;

namespace DocMind.Application.Services;

internal enum NotebookIntent { Ordinary, Inventory, NamedFile, Mixed }

internal static partial class NotebookOverviewPolicy
{
    internal static NotebookIntent ClassifyOverview(string query, IReadOnlyList<ScopedSource> sources)
    {
        if (QueryMentionsSpecificFile(query, sources)) return NotebookIntent.NamedFile;
        return IsPureNotebookOverviewQuery(query) ? NotebookIntent.Inventory : NotebookIntent.Mixed;
    }

    // Only shortcut a recognized inventory request when every remaining word describes the inventory
    // or its presentation. Unknown topics, identifiers, calculations and currency codes need the planner.
    private static readonly HashSet<string> OverviewTerms = AccentInsensitiveText.Terms("""
        trong các những từng mỗi mọi tất cả toàn bộ file tài liệu notebook nguồn này trên ở đây
        mình tôi bạn chúng ta của đã vừa mới tải lên đưa vào thêm chọn upload có gì bao gồm nào
        tóm tắt chủ đề nội dung chính nói về ngắn gọn sơ lược liệt kê danh sách tên tiêu đề tiếng Việt Anh
        hãy cho biết giúp với được không nhé vui lòng và hay là ra nêu mô tả bằng một câu dòng theo thứ tự
        what which files documents sources each every all the a an of in my our this these are is there
        have been were i we uploaded added selected to current can you please me give provide and their with
        list names titles summarize summary summaries overview brief briefly short main topics contents about
        one sentence per file english vietnamese
        """).ToHashSet(StringComparer.Ordinal);

    [GeneratedRegex(@"\btong quan\b|\b[0-9]{1,2}(?:\s*[-–—]\s*[0-9]{1,2})?\s+(?:cau|dong|sentences?|lines?)\b")]
    private static partial Regex OverviewFormat();

    private static bool IsPureNotebookOverviewQuery(string query)
        => AccentInsensitiveText.Terms(OverviewFormat().Replace(AccentInsensitiveText.Fold(query), " ")).All(OverviewTerms.Contains);

    internal static bool IsNotebookOverviewQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;
        if (ExtractDistinctIdentifierQueries(query).Length >= 2) return false;
        var norm = string.Join(' ', AccentInsensitiveText.Terms(query));
        if (norm.Length == 0) return false;

        var hasDocCollection = norm.Contains("cac file", StringComparison.Ordinal)
            || norm.Contains("nhung file", StringComparison.Ordinal)
            || norm.Contains("tung file", StringComparison.Ordinal)
            || norm.Contains("moi file", StringComparison.Ordinal)
            || norm.Contains("cac tai lieu", StringComparison.Ordinal)
            || norm.Contains("tung tai lieu", StringComparison.Ordinal)
            || norm.Contains("moi tai lieu", StringComparison.Ordinal)
            || norm.Contains("tat ca tai lieu", StringComparison.Ordinal)
            || norm.Contains("tat ca file", StringComparison.Ordinal)
            || norm.Contains("toan bo tai lieu", StringComparison.Ordinal)
            || norm.Contains("trong notebook", StringComparison.Ordinal)
            || norm.Contains("files", StringComparison.Ordinal)
            || norm.Contains("documents", StringComparison.Ordinal)
            || norm.Contains("sources", StringComparison.Ordinal)
            || norm.Contains("each file", StringComparison.Ordinal)
            || norm.Contains("every file", StringComparison.Ordinal);
        if (!hasDocCollection) return false;

        return norm.Contains("co nhung gi", StringComparison.Ordinal)
            || norm.Contains("co gi", StringComparison.Ordinal)
            || norm.Contains("gom nhung gi", StringComparison.Ordinal)
            || norm.Contains("tom tat", StringComparison.Ordinal)
            || norm.Contains("tong quan", StringComparison.Ordinal)
            || norm.Contains("chu de", StringComparison.Ordinal)
            || norm.Contains("liet ke", StringComparison.Ordinal)
            || norm.Contains("danh sach", StringComparison.Ordinal)
            || norm.Contains("summarize", StringComparison.Ordinal)
            || norm.Contains("summary", StringComparison.Ordinal)
            || norm.Contains("overview", StringComparison.Ordinal)
            || norm.Contains("what files", StringComparison.Ordinal)
            || norm.Contains("what documents", StringComparison.Ordinal)
            || norm.Contains("list all", StringComparison.Ordinal);
    }

    internal static bool QueryMentionsSpecificFile(string query, IReadOnlyList<ScopedSource> sources)
    {
        if (string.IsNullOrWhiteSpace(query) || sources.Count == 0) return false;
        foreach (var source in sources)
        {
            if (string.IsNullOrWhiteSpace(source.FileName)) continue;
            if (query.Contains(source.FileName, StringComparison.OrdinalIgnoreCase))
                return true;
            var stem = Path.GetFileNameWithoutExtension(source.FileName);
            if (stem.Length >= 4 && query.Contains(stem, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static string[] ExtractDistinctIdentifierQueries(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        var matches = Regex.Matches(
            query,
            @"(?<![A-Za-z0-9-])(?:[A-Za-z]{1,6}[-_]?[0-9][A-Za-z0-9-]{2,}|[0-9]{2,4}-[0-9A-Za-z]{2,}|[0-9]{5,})(?![A-Za-z0-9-])");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var codes = new List<string>();
        foreach (Match m in matches)
        {
            var token = m.Value.Trim();
            // Skip ISO dates (YYYY-MM-DD) or 4-digit years.
            if (Regex.IsMatch(token, @"^(?:19|20)\d{2}(?:-\d{2}-\d{2})?$"))
                continue;
            if (seen.Add(token))
                codes.Add(token);
            if (codes.Count >= 5) break;
        }
        return codes.Count >= 2 ? codes.ToArray() : [];
    }
}
