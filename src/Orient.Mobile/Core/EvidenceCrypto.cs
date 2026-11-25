using System.Security.Cryptography;

namespace Orient.Mobile.Core;

/// <summary>
/// AES-256-GCM file envelope for evidence at rest: [12-byte nonce][16-byte tag][ciphertext].
/// SHA-256 is computed over the PLAIN bytes (exactly what will be uploaded), ARCHITECTURE §6.2.
/// </summary>
public static class EvidenceCrypto
{
    public const int KeyBytes = 32;
    public const int NonceBytes = 12;
    public const int TagBytes = 16;

    public static byte[] Encrypt(ReadOnlySpan<byte> plain, ReadOnlySpan<byte> key, ReadOnlySpan<byte> associatedData = default)
    {
        if (key.Length != KeyBytes) throw new ArgumentException("AES-256 key must be 32 bytes.", nameof(key));
        var output = new byte[NonceBytes + TagBytes + plain.Length];
        var nonce = output.AsSpan(0, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var gcm = new AesGcm(key, TagBytes);
        gcm.Encrypt(nonce, plain, output.AsSpan(NonceBytes + TagBytes), output.AsSpan(NonceBytes, TagBytes), associatedData);
        return output;
    }

    public static byte[] Decrypt(ReadOnlySpan<byte> envelope, ReadOnlySpan<byte> key, ReadOnlySpan<byte> associatedData = default)
    {
        if (key.Length != KeyBytes) throw new ArgumentException("AES-256 key must be 32 bytes.", nameof(key));
        if (envelope.Length < NonceBytes + TagBytes) throw new CryptographicException("Evidence envelope is truncated.");
        var plain = new byte[envelope.Length - NonceBytes - TagBytes];
        using var gcm = new AesGcm(key, TagBytes);
        gcm.Decrypt(envelope[..NonceBytes], envelope[(NonceBytes + TagBytes)..], envelope.Slice(NonceBytes, TagBytes), plain, associatedData);
        return plain;
    }

    public static string Sha256Hex(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));
}
