using DocMind.Domain.Models;

namespace DocMind.Application.Services;

internal static class CitationPolicy
{
    internal static IReadOnlyList<Citation> BuildCitations(IReadOnlyList<RetrievalResult> hits)
    {
        return hits
            .Select((h, idx) => new Citation(
                Index: idx + 1,
                ChunkId: h.ChunkId,
                DocumentId: h.DocumentId,
                FileName: h.FileName,
                PageNumber: h.PageNumber,
                SectionTitle: h.SectionTitle,
                Snippet: h.Content.Length > 280 ? h.Content[..280] + "..." : h.Content,
                Score: h.RrfScore,
                IsOcr: h.IsOcr,
                OcrConfidence: h.OcrConfidence,
                NeedsReview: h.NeedsReview,
                SourceMeta: h.SourceMeta,
                VectorScore: h.VectorRanked || h.VectorScore != 0 ? h.VectorScore : null,
                LexicalScore: h.LexicalRanked || h.LexicalScore != 0 ? h.LexicalScore : null,
                RerankScore: h.RerankScore))
            .ToList();
    }

    private const int DefaultPersistedCitationCap = 24;
    private const int MaxPersistedCitations = 128;

    internal static IReadOnlyList<Citation> SelectPersistedCitations(string answer, IReadOnlyList<Citation> citations)
    {
        if (citations.Count <= DefaultPersistedCitationCap)
            return citations;

        var cited = new HashSet<int>();
        if (!string.IsNullOrEmpty(answer))
        {
            foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(answer, @"\[(\d{1,4})\]"))
            {
                if (int.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var idx) && idx >= 1)
                {
                    cited.Add(idx);
                }
            }
        }

        if (cited.Count == 0)
            return citations.Take(DefaultPersistedCitationCap).ToArray();

        // Prioritize explicitly cited passages (preserving original Index so [39]/[43] resolve after reload),
        // then pad with leading citations up to DefaultPersistedCitationCap.
        var kept = new List<Citation>(Math.Min(citations.Count, MaxPersistedCitations));
        var keptIndices = new HashSet<int>();
        foreach (var c in citations)
        {
            if (cited.Contains(c.Index) && kept.Count < MaxPersistedCitations && keptIndices.Add(c.Index))
                kept.Add(c);
        }
        foreach (var c in citations)
        {
            if (kept.Count >= DefaultPersistedCitationCap) break;
            if (keptIndices.Add(c.Index))
                kept.Add(c);
        }
        kept.Sort((a, b) => a.Index.CompareTo(b.Index));
        return kept;
    }
}
