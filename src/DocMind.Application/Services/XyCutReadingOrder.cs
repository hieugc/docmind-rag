using DocMind.Application.Abstractions;

namespace DocMind.Application.Services;

public static class XyCutReadingOrder
{
    public static IReadOnlyList<LayoutRegion> Sort(IReadOnlyList<LayoutRegion> regions)
    {
        var kept = regions.Where(r => !r.IsNoise).ToArray();
        var captions = kept.Where(r => r.RegionType is "figure_caption" or "table_caption").ToArray();
        var parents = new Dictionary<LayoutRegion, List<LayoutRegion>>();
        foreach (var caption in captions)
        {
            var type = caption.RegionType == "figure_caption" ? "figure" : "table";
            var parent = kept.Where(r => r.RegionType == type)
                .OrderBy(r => Math.Abs((r.Left + r.Right - caption.Left - caption.Right) / 2)
                    + Math.Min(Math.Abs(r.Bottom - caption.Top), Math.Abs(caption.Bottom - r.Top)))
                .FirstOrDefault();
            if (parent is null) continue;
            if (!parents.TryGetValue(parent, out var list)) parents[parent] = list = [];
            list.Add(caption);
        }
        var attached = parents.Values.SelectMany(c => c).ToHashSet();
        var ordered = Cut(kept.Where(r => !attached.Contains(r)).ToArray());
        return ordered.SelectMany(r => parents.TryGetValue(r, out var children)
            ? new[] { r }.Concat(children.OrderBy(c => c.Top)) : new[] { r }).ToArray();
    }

    private static IEnumerable<LayoutRegion> Cut(LayoutRegion[] regions)
    {
        if (regions.Length < 2) return regions;
        // Full-width blocks naturally interrupt column gaps; cut horizontal bands first.
        foreach (var vertical in new[] { false, true })
        {
            var sorted = regions.OrderBy(r => vertical ? r.Left : r.Top).ToArray();
            var end = vertical ? sorted[0].Right : sorted[0].Bottom;
            for (var i = 1; i < sorted.Length; i++)
            {
                var start = vertical ? sorted[i].Left : sorted[i].Top;
                if (start > end + 1)
                    return Cut(sorted[..i]).Concat(Cut(sorted[i..]));
                end = Math.Max(end, vertical ? sorted[i].Right : sorted[i].Bottom);
            }
        }
        return regions.OrderBy(r => r.Top).ThenBy(r => r.Left);
    }
}
