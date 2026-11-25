using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Core;
using Orient.Mobile.Data;
using Orient.Mobile.Models.Local;

namespace Orient.Mobile.Services;

/// <summary>
/// Evidence files under AppDataDirectory/evidence, encrypted with AES-256-GCM (key in SecureStorage).
/// SHA-256 is computed over the plain bytes that will be uploaded. Files are removed only after the server
/// confirmed receipt and local retention passed.
/// </summary>
public sealed class EvidenceStore
{
    private readonly LocalDatabase _db;
    private readonly SecureKeyStore _keys;

    public EvidenceStore(LocalDatabase db, SecureKeyStore keys)
    {
        _db = db;
        _keys = keys;
    }

    public static string Folder
    {
        get
        {
            var dir = Path.Combine(FileSystem.AppDataDirectory, "evidence");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>Encrypts and stores the bytes; returns the EvidenceRef to embed in the transaction. Row is inserted by the caller's transaction.</summary>
    public async Task<(EvidenceRef Ref, LocalEvidence Row)> PrepareAsync(byte[] plain, OwnerType ownerType, Guid ownerId, EvidenceKind kind,
        string contentType, DateTime capturedUtc, ImageQuality? quality, int? faces, bool? liveness, bool? manualCapture = null)
    {
        var id = Guid.NewGuid();
        var sha = EvidenceCrypto.Sha256Hex(plain);
        var key = await _keys.GetEvidenceKeyAsync();
        // Associated data binds the ciphertext to its evidence id (a swapped file fails to decrypt).
        var envelope = EvidenceCrypto.Encrypt(plain, key, id.ToByteArray());
        var path = Path.Combine(Folder, id.ToString("N") + ".bin");
        await File.WriteAllBytesAsync(path, envelope);

        var evRef = new EvidenceRef
        {
            EvidenceId = id,
            Kind = kind,
            Sha256 = sha,
            SizeBytes = plain.LongLength,
            ContentType = contentType,
            CapturedUtc = capturedUtc,
            SharpnessScore = quality?.SharpnessScore,
            BrightnessScore = quality?.BrightnessScore,
            FacesDetected = faces,
            LivenessPassed = liveness,
            ManualCapture = manualCapture
        };
        var row = new LocalEvidence
        {
            EvidenceId = id,
            OwnerType = ownerType,
            OwnerId = ownerId,
            Kind = kind,
            EncryptedPath = path,
            Sha256 = sha,
            SizeBytes = plain.LongLength,
            ContentType = contentType,
            CapturedUtc = capturedUtc
        };
        return (evRef, row);
    }

    /// <summary>Decrypts to memory and re-verifies the SHA-256 (detects local corruption before upload).</summary>
    public async Task<byte[]> ReadPlainAsync(LocalEvidence ev)
    {
        var key = await _keys.GetEvidenceKeyAsync();
        var envelope = await File.ReadAllBytesAsync(ev.EncryptedPath);
        var plain = EvidenceCrypto.Decrypt(envelope, key, ev.EvidenceId.ToByteArray());
        var sha = EvidenceCrypto.Sha256Hex(plain);
        if (!string.Equals(sha, ev.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Local evidence file is corrupted (hash mismatch).");
        return plain;
    }

    /// <summary>Removes a file that was prepared but whose transaction was never saved (user cancelled).</summary>
    public static void Discard(LocalEvidence row)
    {
        try { if (File.Exists(row.EncryptedPath)) File.Delete(row.EncryptedPath); } catch (IOException) { }
    }

    public static long FolderSizeBytes()
    {
        try { return new DirectoryInfo(Folder).EnumerateFiles().Sum(f => f.Length); }
        catch (IOException) { return 0; }
    }
}
