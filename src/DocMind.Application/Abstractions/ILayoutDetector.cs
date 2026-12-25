namespace DocMind.Application.Abstractions;

public sealed record LayoutRegion(string RegionType, double Left, double Top, double Right, double Bottom, double Confidence = 1)
{
    public bool IsNoise => RegionType is "abandon" or "header" or "footer";
}

public interface ILayoutDetector
{
    string? UnavailableReason { get; }
    Task<IReadOnlyList<LayoutRegion>> DetectAsync(byte[] pagePng, CancellationToken ct = default);
}

public interface IRawLayoutDetector
{
    Task<IReadOnlyList<LayoutRegion>> DetectAllAsync(byte[] pagePng, CancellationToken ct = default);
}
