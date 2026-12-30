namespace DocMind.Infrastructure.Options;

public sealed class ApiOptions
{
    public const string SectionName = "Api";

    public long MaxUploadBytes { get; set; } = 50L * 1024 * 1024;
    public int RagRateLimitPermitsPerMinute { get; set; } = 60;
    public int AuthRedeemRateLimitPermitsPerMinute { get; set; } = 10;
    public int AdminKeyRateLimitPermitsPerMinute { get; set; } = 60;
    public int PreAuthIpRateLimitPermitsPerMinute { get; set; } = 600;
    public string[] TrustedProxies { get; set; } = [];
    public string[] TrustedNetworks { get; set; } = [];
    public bool TrustCloudflareHeaders { get; set; } = false;
    public string EdgeSharedSecret { get; set; } = string.Empty;
    public int ForwardLimit { get; set; } = 1;
}
