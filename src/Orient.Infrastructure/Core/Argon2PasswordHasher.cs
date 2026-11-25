using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;
using Orient.Application.Abstractions;

namespace Orient.Infrastructure.Core;

/// <summary>
/// Argon2id password hashing. Encoded format (PHC-style):
/// <c>$argon2id$v=19$m=65536,t=3,p=2$&lt;b64 salt&gt;$&lt;b64 hash&gt;</c>
/// </summary>
public sealed class Argon2PasswordHasher : IPasswordHasher
{
    public const int MemoryKiB = 65536;   // 64 MiB
    public const int Iterations = 3;
    public const int Parallelism = 2;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    public string Hash(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Compute(password, salt, MemoryKiB, Iterations, Parallelism, HashBytes);
        return $"$argon2id$v=19$m={MemoryKiB},t={Iterations},p={Parallelism}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public bool Verify(string password, string encodedHash, out bool needsRehash)
    {
        needsRehash = false;
        if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(encodedHash)) return false;

        // ["", "argon2id", "v=19", "m=..,t=..,p=..", salt, hash]
        var parts = encodedHash.Split('$');
        if (parts.Length != 6 || parts[1] != "argon2id") return false;

        int m = 0, t = 0, p = 0;
        foreach (var kv in parts[3].Split(','))
        {
            var pair = kv.Split('=');
            if (pair.Length != 2 || !int.TryParse(pair[1], out var v)) return false;
            switch (pair[0]) { case "m": m = v; break; case "t": t = v; break; case "p": p = v; break; }
        }
        if (m <= 0 || t <= 0 || p <= 0) return false;

        byte[] salt, expected;
        try
        {
            salt = Convert.FromBase64String(parts[4]);
            expected = Convert.FromBase64String(parts[5]);
        }
        catch (FormatException) { return false; }

        var actual = Compute(password, salt, m, t, p, expected.Length);
        var ok = CryptographicOperations.FixedTimeEquals(actual, expected);
        needsRehash = ok && (m < MemoryKiB || t < Iterations || p != Parallelism);
        return ok;
    }

    private static byte[] Compute(string password, byte[] salt, int memoryKiB, int iterations, int parallelism, int length)
    {
        using var argon = new Argon2id(Encoding.UTF8.GetBytes(password))
        {
            Salt = salt,
            MemorySize = memoryKiB,
            Iterations = iterations,
            DegreeOfParallelism = parallelism
        };
        return argon.GetBytes(length);
    }
}
