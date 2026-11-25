using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Orient.Infrastructure.Imaging;

public sealed record ApkSigner(int Scheme, string CertificateSha256, string Subject, bool SignatureValid);

public sealed record ApkSignatureInfo(bool HasSigningBlock, IReadOnlyList<ApkSigner> Signers, string? Error)
{
    public static ApkSignatureInfo Fail(string error) => new(false, Array.Empty<ApkSigner>(), error);
}

/// <summary>
/// Security review L-05: reads the APK Signature Scheme v2/v3 block (https://source.android.com/docs/security/features/apksigning/v2)
/// and returns each signer's certificate SHA-256 (lower-case hex of the DER certificate, the same value as
/// <c>apksigner verify --print-certs</c> "SHA-256 digest"). For every signer it also checks that the signer's public key matches
/// the certificate and that a signature over the signed-data block verifies with it.
/// It does NOT recompute the content digests over the whole APK: Android does that on every install and rejects a package
/// whose content does not match, so a pinned certificate here + Android's install check together prove who built the APK.
/// </summary>
public static class ApkSignatureReader
{
    private const uint EocdSignature = 0x06054b50;
    private const uint V2BlockId = 0x7109871a;
    private const uint V3BlockId = 0xf05368c0;
    private const uint V31BlockId = 0x1b93ad61;
    private static ReadOnlySpan<byte> Magic => "APK Sig Block 42"u8;
    private const int MaxBlockBytes = 32 * 1024 * 1024;

    public static ApkSignatureInfo Read(Stream apk)
    {
        if (!apk.CanSeek) return ApkSignatureInfo.Fail("The upload stream is not seekable.");
        try
        {
            var cdOffset = FindCentralDirectoryOffset(apk);
            if (cdOffset is null) return ApkSignatureInfo.Fail("The archive has no end-of-central-directory record.");
            if (cdOffset < 32) return new(false, Array.Empty<ApkSigner>(), "The APK has no v2/v3 signing block (v1-only or unsigned).");

            var footer = ReadAt(apk, cdOffset.Value - 24, 24);
            if (!footer.AsSpan(8).SequenceEqual(Magic)) return new(false, Array.Empty<ApkSigner>(), "The APK has no v2/v3 signing block (v1-only or unsigned).");
            var blockSize = BinaryPrimitives.ReadUInt64LittleEndian(footer);
            if (blockSize < 24 || blockSize > MaxBlockBytes || (long)blockSize + 8 > cdOffset) return ApkSignatureInfo.Fail("The APK signing block is malformed.");
            var block = ReadAt(apk, cdOffset.Value - (long)blockSize - 8, (int)blockSize + 8);
            if (BinaryPrimitives.ReadUInt64LittleEndian(block) != blockSize) return ApkSignatureInfo.Fail("The APK signing block sizes do not match.");

            var signers = new List<ApkSigner>();
            var pairs = block.AsSpan(8, block.Length - 8 - 24);
            while (pairs.Length >= 12)
            {
                var len = BinaryPrimitives.ReadUInt64LittleEndian(pairs);
                if (len < 4 || len > (ulong)(pairs.Length - 8)) return ApkSignatureInfo.Fail("The APK signing block has a malformed entry.");
                var id = BinaryPrimitives.ReadUInt32LittleEndian(pairs[8..]);
                var value = pairs.Slice(12, (int)len - 4);
                if (id == V2BlockId) ParseSigners(value, 2, signers);
                else if (id is V3BlockId or V31BlockId) ParseSigners(value, 3, signers);
                pairs = pairs[(8 + (int)len)..];
            }
            return signers.Count == 0
                ? new(true, signers, "The APK signing block contains no v2/v3 signer.")
                : new(true, signers, null);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException or IOException or CryptographicException or EndOfStreamException)
        {
            return ApkSignatureInfo.Fail("The APK signature data could not be read: " + ex.Message);
        }
        finally
        {
            apk.Position = 0;
        }
    }

    private static long? FindCentralDirectoryOffset(Stream s)
    {
        var tailLen = (int)Math.Min(s.Length, 22 + 65535);
        if (tailLen < 22) return null;
        var tail = ReadAt(s, s.Length - tailLen, tailLen);
        for (var i = tail.Length - 22; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) != EocdSignature) continue;
            var commentLen = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20));
            if (i + 22 + commentLen != tail.Length) continue;
            return BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i + 16));
        }
        return null;
    }

    private static byte[] ReadAt(Stream s, long offset, int count)
    {
        if (offset < 0 || offset + count > s.Length) throw new FormatException("Offset outside the file.");
        s.Position = offset;
        var buf = new byte[count];
        s.ReadExactly(buf);
        return buf;
    }

    private static ReadOnlySpan<byte> LengthPrefixed(ref ReadOnlySpan<byte> span)
    {
        if (span.Length < 4) throw new FormatException("Truncated length prefix.");
        var len = BinaryPrimitives.ReadUInt32LittleEndian(span);
        if (len > span.Length - 4) throw new FormatException("Length prefix exceeds the remaining data.");
        var item = span.Slice(4, (int)len);
        span = span[(4 + (int)len)..];
        return item;
    }

    private static void ParseSigners(ReadOnlySpan<byte> value, int scheme, List<ApkSigner> result)
    {
        var signers = LengthPrefixed(ref value);
        while (signers.Length > 0)
        {
            var signer = LengthPrefixed(ref signers);
            var signedData = LengthPrefixed(ref signer);
            if (scheme == 3) signer = signer[8..]; // minSdk, maxSdk
            var signatures = LengthPrefixed(ref signer);
            var publicKey = LengthPrefixed(ref signer).ToArray();

            var sd = signedData;
            _ = LengthPrefixed(ref sd); // digests
            var certs = LengthPrefixed(ref sd);
            if (certs.Length == 0) throw new FormatException("Signer has no certificate.");
            var certDer = LengthPrefixed(ref certs).ToArray();
            using var cert = X509CertificateLoader.LoadCertificate(certDer);
            var keyMatches = cert.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(publicKey);
            var valid = keyMatches && VerifyAny(signatures, signedData, publicKey);
            result.Add(new ApkSigner(scheme, Convert.ToHexString(SHA256.HashData(certDer)).ToLowerInvariant(), cert.Subject, valid));
        }
    }

    private static bool VerifyAny(ReadOnlySpan<byte> signatures, ReadOnlySpan<byte> signedData, byte[] spki)
    {
        while (signatures.Length > 0)
        {
            var sig = LengthPrefixed(ref signatures);
            var algorithm = BinaryPrimitives.ReadUInt32LittleEndian(sig);
            var rest = sig[4..];
            var bytes = LengthPrefixed(ref rest);
            if (Verify(algorithm, signedData, bytes, spki)) return true;
        }
        return false;
    }

    private static bool Verify(uint algorithm, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, byte[] spki)
    {
        try
        {
            switch (algorithm)
            {
                case 0x0101 or 0x0102 or 0x0103 or 0x0104 or 0x0421:
                {
                    using var rsa = RSA.Create();
                    rsa.ImportSubjectPublicKeyInfo(spki, out _);
                    var hash = algorithm is 0x0102 or 0x0104 ? HashAlgorithmName.SHA512 : HashAlgorithmName.SHA256;
                    var padding = algorithm is 0x0101 or 0x0102 ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1;
                    return rsa.VerifyData(data, signature, hash, padding);
                }
                case 0x0201 or 0x0202 or 0x0423:
                {
                    using var ec = ECDsa.Create();
                    ec.ImportSubjectPublicKeyInfo(spki, out _);
                    var hash = algorithm == 0x0202 ? HashAlgorithmName.SHA512 : HashAlgorithmName.SHA256;
                    return ec.VerifyData(data, signature, hash, DSASignatureFormat.Rfc3279DerSequence);
                }
                default:
                    return false; // DSA and unknown algorithms are not accepted
            }
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
