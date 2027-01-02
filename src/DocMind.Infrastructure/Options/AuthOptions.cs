namespace DocMind.Infrastructure.Options;

public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    /// <summary>
    /// "DemoBypass" (default for zero-config local/CI) or "Enforced" (Admin + Recruiter invite tokens).
    /// </summary>
    public string Mode { get; set; } = "DemoBypass";
    public string SigningKey { get; set; } = "docmind-dev-signing-key-change-in-production-32bytes!";
    public string AdminApiKey { get; set; } = "docmind-admin-dev-key";
    public Guid DemoTenantId { get; set; } = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public int ExpiredAccountPurgeGraceHours { get; set; } = 24;
    public int ExpiredAccountCleanupIntervalMinutes { get; set; } = 60;
    /// <summary>
    /// When null, defaults to true outside Development so cookie-authenticated mutations fail closed
    /// when both Origin and Sec-Fetch-Site headers are absent.
    /// </summary>
    public bool? RequireStrictCsrfOrigin { get; set; }
    /// <summary>
    /// Host-signed JWT signing keys indexed by <c>Tenant.SigningKeyRef</c> (supports HS256 shared secrets or RS256 PEM public keys).
    /// </summary>
    public Dictionary<string, string> TenantSigningKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
