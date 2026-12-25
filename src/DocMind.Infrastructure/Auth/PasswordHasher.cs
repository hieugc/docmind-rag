using System.Security.Cryptography;

namespace DocMind.Infrastructure.Auth;

/// <summary>
/// Built-in PBKDF2-SHA256 password hasher avoiding external package dependencies.
/// Stored format: pbkdf2_sha256$100000$&lt;base64-salt&gt;$&lt;base64-hash&gt;.
/// </summary>
public static class PasswordHasher
{
    private const string AlgorithmPrefix = "pbkdf2_sha256";
    private const int SaltBytes = 16;
    private const int KeyBytes = 32;
    private const int DefaultIterations = 100_000;

    public static string? NormalizeEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        return email.Trim().ToLowerInvariant();
    }

    public static string HashPassword(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, DefaultIterations, HashAlgorithmName.SHA256, KeyBytes);
        return $"{AlgorithmPrefix}${DefaultIterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifyPassword(string? password, string? encodedHash)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(encodedHash))
            return false;

        var parts = encodedHash.Split('$');
        if (parts.Length != 4 || parts[0] != AlgorithmPrefix)
            return false;
        if (!int.TryParse(parts[1], out var iterations) || iterations is < 10_000 or > 1_000_000)
            return false;

        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
