using System.Security.Cryptography;
using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orient.Application.Abstractions;
using Orient.Application.Common;
using Orient.Application.Evidence;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Data;
using Orient.Infrastructure.Imaging;
using Orient.Infrastructure.Security;
using Orient.Infrastructure.Verification;

namespace Orient.Infrastructure.Services;

/// <summary>Evidence binaries (PUT evidence/{id}): declared-only, size caps, magic-byte type checks, SHA-256 integrity, image decode, optional AV scan.</summary>
public sealed class EvidenceService(IngestionSupport s, IEvidenceStorage storage, IAntivirusScanner av, IOptions<EvidenceStorageOptions> storageOptions,
    IOptions<ApiBehaviorOptions> api, ILogger<EvidenceService> logger)
{
    public long MaxRequestFileBytes => s.MaxEvidenceBytes;

    private async Task RecordFailureAsync(Guid id, string error, CancellationToken ct)
    {
        try
        {
            using var cn = await s.Factory.OpenAsync(ct);
            await cn.ExecuteAsync(new CommandDefinition(
                "UPDATE dbo.AppEvidence SET UploadAttempts = UploadAttempts + 1, LastUploadError = @error WHERE EvidenceID = @id AND ReceivedUtc IS NULL",
                new { id, error = Db.Truncate(error, 500) }, cancellationToken: ct));
        }
        catch (Exception ex) { logger.LogWarning(ex, "Could not record evidence upload failure for {EvidenceId}", id); }
    }

    private OrientApiException Invalid(string message) => new(400, ErrorCodes.EvidenceInvalidFile, message);

    public async Task<EvidenceUploadResult> UploadAsync(CallerContext caller, Guid evidenceId, EvidenceUploadMetadata meta, Stream file, CancellationToken ct)
    {
        var v = new Application.Validation.ValidationBuilder();
        v.NotEmpty(evidenceId, "evidenceId");
        v.Defined(meta.OwnerType, "ownerType");
        v.NotEmpty(meta.OwnerId, "ownerId");
        v.Defined(meta.Kind, "kind");
        if (!EvidencePolicy.IsSha256Hex(EvidencePolicy.NormalizeSha256(meta.Sha256))) v.Add("sha256", "Must be a 64-character hex SHA-256.");
        v.ThrowIfAny();
        var declaredSha = EvidencePolicy.NormalizeSha256(meta.Sha256);

        EvidenceRow? row;
        using (var cn = await s.Factory.OpenAsync(ct))
            row = await cn.QuerySingleOrDefaultAsync<EvidenceRow>(new CommandDefinition($"SELECT {EvidenceStore.Columns} FROM dbo.AppEvidence WHERE EvidenceID = @evidenceId",
                new { evidenceId }, cancellationToken: ct));
        if (row is null || row.EmployeeID != caller.EmployeeId)
            throw new OrientApiException(404, ErrorCodes.EvidenceUnknown, "This evidence was not declared by any of your transactions. Upload the transaction first.");
        if (row.OwnerType != (byte)meta.OwnerType || row.OwnerID != meta.OwnerId || row.Kind != (byte)meta.Kind)
            throw OrientApiException.Validation("ownerId", "ownerType/ownerId/kind do not match the declared evidence.");
        if (!string.Equals(row.DeclaredSha256.Trim(), declaredSha, StringComparison.Ordinal))
            throw new OrientApiException(400, ErrorCodes.EvidenceHashMismatch, "sha256 does not match the hash declared with the transaction.");

        if (row.ReceivedUtc is not null)
            return await ResultAsync(row, alreadyExisted: true, ct);

        // ---- read with a hard cap (never trust Content-Length)
        var cap = s.MaxEvidenceBytes;
        byte[] bytes;
        using (var ms = new MemoryStream())
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await file.ReadAsync(buffer, ct)) > 0)
            {
                ms.Write(buffer, 0, read);
                if (ms.Length > cap)
                {
                    await RecordFailureAsync(evidenceId, "File too large", ct);
                    throw new OrientApiException(413, ErrorCodes.EvidenceTooLarge, $"The file exceeds the maximum of {cap / (1024 * 1024)} MB.");
                }
            }
            bytes = ms.ToArray();
        }
        if (bytes.Length == 0) throw Invalid("The file is empty.");

        var actualSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (actualSha != declaredSha)
        {
            await RecordFailureAsync(evidenceId, "SHA-256 mismatch", ct);
            throw new OrientApiException(400, ErrorCodes.EvidenceHashMismatch, "The SHA-256 of the received bytes does not match the declared hash. Re-upload the file.",
                extensions: new Dictionary<string, object?> { ["receivedSha256"] = actualSha });
        }

        // ---- real type from magic bytes, kind-appropriate
        var type = ImageAnalyzer.DetectType(bytes);
        var family = type switch
        {
            DetectedFileType.Jpeg or DetectedFileType.Png => EvidenceFileFamily.Image,
            DetectedFileType.Pdf => EvidenceFileFamily.Pdf,
            DetectedFileType.M4a => EvidenceFileFamily.Audio,
            _ => (EvidenceFileFamily?)null
        };
        if (family is null || !EvidencePolicy.AllowedFamilies(meta.Kind).Contains(family.Value))
        {
            await RecordFailureAsync(evidenceId, $"Rejected file type {type}", ct);
            await SecurityAsync(caller, evidenceId, $"Rejected evidence upload: detected type {type} is not allowed for {meta.Kind}.", ct);
            throw Invalid($"The file content ({type}) is not allowed for {meta.Kind}.");
        }

        ImageInspection? inspection = null;
        if (family == EvidenceFileFamily.Image)
        {
            if (bytes.Length > storageOptions.Value.MaxFileBytes)
                throw new OrientApiException(413, ErrorCodes.EvidenceTooLarge, $"Images may be at most {storageOptions.Value.MaxFileBytes / (1024 * 1024)} MB.");
            inspection = ImageAnalyzer.Inspect(bytes, maxDimension: 1600);
            if (!inspection.IsValid)
            {
                await RecordFailureAsync(evidenceId, inspection.Error ?? "Undecodable image", ct);
                await SecurityAsync(caller, evidenceId, $"Rejected evidence upload: {inspection.Error}", ct);
                throw Invalid(inspection.Error ?? "The image could not be decoded.");
            }
        }
        else if (family == EvidenceFileFamily.Pdf && !ImageAnalyzer.IsPdfSafe(bytes))
        {
            await RecordFailureAsync(evidenceId, "PDF contains active content", ct);
            await SecurityAsync(caller, evidenceId, "Rejected PDF with JavaScript/launch actions/embedded files.", ct);
            throw Invalid("The PDF contains active content (JavaScript, actions or embedded files) and was rejected.");
        }

        var avStatus = AvScanResult.NotScanned;
        if (av.Enabled)
        {
            avStatus = await av.ScanAsync(bytes, ct);
            if (avStatus == AvScanResult.Infected)
            {
                await RecordFailureAsync(evidenceId, "Antivirus: threat detected", ct);
                await SecurityAsync(caller, evidenceId, "Antivirus detected a threat in an evidence upload.", ct, AlertSeverity.Critical);
                throw Invalid("The file was rejected by the antivirus scanner.");
            }
            if (avStatus == AvScanResult.Error && api.Value.AvScanFailClosed)
                throw new OrientApiException(503, ErrorCodes.ServerError, "The antivirus scanner is unavailable. Please retry later.");
        }

        // ---- preserve the ORIGINAL bytes (the hash refers to them); file name is the GUID only
        var ext = type switch { DetectedFileType.Jpeg => ".jpg", DetectedFileType.Png => ".png", DetectedFileType.Pdf => ".pdf", _ => ".m4a" };
        var contentType = type switch { DetectedFileType.Jpeg => "image/jpeg", DetectedFileType.Png => "image/png", DetectedFileType.Pdf => "application/pdf", _ => "audio/mp4" };
        StoredEvidence stored;
        using (var ms = new MemoryStream(bytes, writable: false))
            stored = await storage.SaveAsync(evidenceId, meta.Kind, ext, ms, ct);
        if (stored.Sha256 != actualSha) throw new InvalidOperationException("Evidence store write verification failed.");

        var now = s.Clock.UtcNow;
        var updated = await Db.InTransactionAsync(s.Factory, async (cn, tx) =>
        {
            var n = await cn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.AppEvidence
                   SET ReceivedUtc = @now, StoredSha256 = @sha, StoredSizeBytes = @size, StoragePath = @path, ContentType = @contentType,
                       ImageWidth = @w, ImageHeight = @h, PerceptualHash = @phash, AvScanStatus = @av, UploadAttempts = UploadAttempts + 1, LastUploadError = NULL,
                       DuplicateOfEvidenceID = (SELECT TOP (1) x.EvidenceID FROM dbo.AppEvidence AS x
                                                WHERE x.StoredSha256 = @sha AND x.OwnerID <> @ownerId AND x.EvidenceID <> @id ORDER BY x.RowNo)
                 WHERE EvidenceID = @id AND ReceivedUtc IS NULL
                """, new
            {
                id = evidenceId, now, sha = Db.Ansi(actualSha, 64, true), size = (long)bytes.Length, path = stored.RelativePath, contentType = Db.Ansi(contentType, 100),
                w = inspection?.Width, h = inspection?.Height, phash = inspection?.PerceptualHash, av = avStatus == AvScanResult.NotScanned ? (byte?)null : (byte)avStatus,
                ownerId = row.OwnerID
            }, tx, cancellationToken: ct));
            if (n == 0) return false;
            if (meta.OwnerType == OwnerType.Fuel && meta.Kind is EvidenceKind.FuelReceiptPhoto or EvidenceKind.FuelReceiptPdf)
                await cn.ExecuteAsync(new CommandDefinition("UPDATE dbo.AppFuelTransaction SET ReceiptReceivedUtc = ISNULL(ReceiptReceivedUtc, @now) WHERE FuelTransactionID = @ownerId",
                    new { now, ownerId = row.OwnerID }, tx, cancellationToken: ct));
            await OwnerTables.PromoteIfCompleteAsync(cn, tx, meta.OwnerType, row.OwnerID, ct);
            return true;
        }, ct);
        logger.LogInformation("Evidence {EvidenceId} ({Kind}, {Bytes} bytes) stored; sharpness {Sharpness}, brightness {Brightness}",
            evidenceId, meta.Kind, bytes.Length, inspection?.Sharpness, inspection?.Brightness);

        using var cn2 = await s.Factory.OpenAsync(ct);
        var fresh = await cn2.QuerySingleAsync<EvidenceRow>(new CommandDefinition($"SELECT {EvidenceStore.Columns} FROM dbo.AppEvidence WHERE EvidenceID = @evidenceId",
            new { evidenceId }, cancellationToken: ct));
        return await ResultAsync(fresh, alreadyExisted: !updated, ct);
    }

    private async Task<EvidenceUploadResult> ResultAsync(EvidenceRow row, bool alreadyExisted, CancellationToken ct)
    {
        using var cn = await s.Factory.OpenAsync(ct);
        var missing = await EvidenceStore.MissingAsync(cn, null, (OwnerType)row.OwnerType, row.OwnerID, ct);
        if (missing.Count == 0) await OwnerTables.PromoteIfCompleteAsync(cn, null, (OwnerType)row.OwnerType, row.OwnerID, ct);
        return new EvidenceUploadResult
        {
            EvidenceId = row.EvidenceID, AlreadyExisted = alreadyExisted, Sha256 = (row.StoredSha256 ?? row.DeclaredSha256).Trim(), OwnerComplete = missing.Count == 0
        };
    }

    private async Task SecurityAsync(CallerContext caller, Guid evidenceId, string details, CancellationToken ct, AlertSeverity severity = AlertSeverity.Warning)
    {
        try
        {
            using var cn = await s.Factory.OpenAsync(ct);
            await OpsWriter.SecurityEventAsync(cn, null, "EVIDENCE_REJECTED", severity, caller.EmployeeId, caller.DeviceId, caller.IpAddress, caller.CorrelationId,
                $"{evidenceId}: {details}", ct);
        }
        catch (Exception ex) { logger.LogWarning(ex, "Could not write security event"); }
    }

    public async Task<EvidenceStatusResponse> StatusAsync(CallerContext caller, EvidenceStatusRequest req, CancellationToken ct)
    {
        var ids = (req?.EvidenceIds ?? Array.Empty<Guid>()).Distinct().ToList();
        if (ids.Count > 500) throw OrientApiException.Validation("evidenceIds", "At most 500 ids.");
        if (ids.Count == 0) return new EvidenceStatusResponse();
        using var cn = await s.Factory.OpenAsync(ct);
        var present = await cn.QueryAsync<Guid>(new CommandDefinition(
            "SELECT EvidenceID FROM dbo.AppEvidence WHERE EvidenceID IN @ids AND EmployeeID = @me AND ReceivedUtc IS NOT NULL",
            new { ids, me = caller.EmployeeId }, cancellationToken: ct));
        return new EvidenceStatusResponse { Present = present.ToList() };
    }
}
