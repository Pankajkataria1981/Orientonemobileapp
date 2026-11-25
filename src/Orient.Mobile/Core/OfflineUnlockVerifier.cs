using System.Security.Cryptography;
using System.Text;

namespace Orient.Mobile.Core;

/// <summary>
/// PBKDF2-SHA256 password/PIN verifier for offline unlock (ARCHITECTURE §7). The password itself is never stored.
/// Encoded as "pbkdf2-sha256$iterations$saltB64$hashB64".
/// </summary>
public static class OfflineUnlockVerifier
{
    public const int DefaultIterations = 210_000;
    public const int SaltBytes = 16;
    public const int HashBytes = 32;
    private const string Prefix = "pbkdf2-sha256";

    public static string Create(string secret, int iterations = DefaultIterations)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        if (iterations < 10_000) throw new ArgumentOutOfRangeException(nameof(iterations));
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(secret), salt, iterations, HashAlgorithmName.SHA256, HashBytes);
        return $"{Prefix}${iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string secret, string? encoded)
    {
        if (string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(encoded)) return false;
        var parts = encoded.Split('$');
        if (parts.Length != 4 || parts[0] != Prefix) return false;
        if (!int.TryParse(parts[1], out var iterations) || iterations < 10_000) return false;
        byte[] salt, expected;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            expected = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException) { return false; }
        var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(secret), salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>Offline unlock is allowed only before the server-granted OfflineUntilUtc.</summary>
    public static bool IsOfflineWindowOpen(DateTime offlineUntilUtc, DateTime nowUtc) =>
        offlineUntilUtc > DateTime.MinValue && nowUtc < offlineUntilUtc;
}
