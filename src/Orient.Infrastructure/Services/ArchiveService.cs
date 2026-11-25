using System.Data;
using System.Security.Cryptography;
using Dapper;
using Microsoft.Extensions.Logging;
using Orient.Application.Abstractions;
using Orient.Application.Common;
using Orient.Contracts;
using Orient.Infrastructure.Data;

namespace Orient.Infrastructure.Services;

/// <summary>
/// Server side of the Option B photo offload. Serves evidence files to the office archive agent, records the agent's
/// checksum-verified confirmations, hands back files to restore, and writes restored bytes back to the evidence store.
/// Deleting server files is NOT done here — that is the Workers offload job, which only ever deletes office-confirmed rows.
/// </summary>
public sealed class ArchiveService(IDbConnectionFactory factory, IEvidenceStorage storage, ILogger<ArchiveService> logger)
{
    private const long MaxRestoreBytes = 64L * 1024 * 1024;

    public sealed record ArchiveFile(Stream Content, string ContentType, string Sha256, long Size);

    public async Task<ArchivePendingResponse> ListPendingAsync(long afterRowNo, int take, CancellationToken ct)
    {
        if (take is < 1 or > 5000) take = 500;
        using var cn = await factory.OpenAsync(ct);
        var rows = (await cn.QueryAsync<ArchivePendingItem>(new CommandDefinition("dbo.usp_Archive_ListForArchive",
            new { AfterRowNo = afterRowNo, Take = take }, commandType: CommandType.StoredProcedure, cancellationToken: ct))).ToList();
        // Map the DB columns (StoragePath/StoredSha256/StoredSizeBytes) to the DTO shape.
        return new ArchivePendingResponse
        {
            Items = rows,
            NextAfterRowNo = rows.Count == take && rows.Count > 0 ? rows[^1].RowNo : (long?)null
        };
    }

    /// <summary>Opens an on-server evidence file for the agent to pull. Null if the row/file is not available.</summary>
    public async Task<ArchiveFile?> OpenForArchiveAsync(Guid evidenceId, CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        var row = await cn.QuerySingleOrDefaultAsync<(string? StoragePath, string? ContentType, string? StoredSha256, long? StoredSizeBytes, byte ArchiveState)>(
            new CommandDefinition("""
                SELECT StoragePath, ContentType, StoredSha256, StoredSizeBytes, ArchiveState
                FROM dbo.AppEvidence WHERE EvidenceID = @evidenceId AND ReceivedUtc IS NOT NULL AND RetentionStatus = 0
                """, new { evidenceId }, cancellationToken: ct));
        // State 2 (offloaded) has no file on this server; 0/1/4 do.
        if (row.StoragePath is null || row.StoredSha256 is null || row.ArchiveState == 2 || !storage.Exists(row.StoragePath))
            return null;
        return new ArchiveFile(storage.OpenRead(row.StoragePath), row.ContentType ?? "application/octet-stream",
            row.StoredSha256.Trim(), row.StoredSizeBytes ?? 0);
    }

    public async Task<ArchiveConfirmResponse> ConfirmAsync(ArchiveConfirmRequest req, CancellationToken ct)
    {
        var items = (req.Items ?? Array.Empty<ArchiveConfirmItem>()).Where(i => i.EvidenceId != Guid.Empty).Take(2000).ToList();
        if (items.Count == 0) return new ArchiveConfirmResponse();
        var rejections = new List<ArchiveConfirmRejection>();
        var accepted = 0;
        using var cn = await factory.OpenAsync(ct);
        foreach (var it in items)
        {
            var sha = (it.Sha256 ?? "").Trim();
            var r = await cn.QuerySingleAsync<(bool Accepted, string Reason)>(new CommandDefinition("dbo.usp_Archive_ConfirmArchived",
                new { it.EvidenceId, Sha256 = sha.Length == 64 ? sha : null, req.AgentId }, commandType: CommandType.StoredProcedure, cancellationToken: ct));
            if (r.Accepted) accepted++;
            else rejections.Add(new ArchiveConfirmRejection { EvidenceId = it.EvidenceId, Reason = r.Reason });
        }
        if (rejections.Count > 0)
            logger.LogWarning("Archive confirm: {Accepted} accepted, {Rejected} rejected (agent {Agent})", accepted, rejections.Count, req.AgentId);
        return new ArchiveConfirmResponse { Accepted = accepted, Rejected = rejections.Count, Rejections = rejections };
    }

    public async Task<ArchiveRestoreResponse> ListRestoreRequestsAsync(int take, CancellationToken ct)
    {
        if (take is < 1 or > 5000) take = 200;
        using var cn = await factory.OpenAsync(ct);
        var rows = (await cn.QueryAsync<ArchiveRestoreItem>(new CommandDefinition("dbo.usp_Archive_ListRestoreRequests",
            new { Take = take }, commandType: CommandType.StoredProcedure, cancellationToken: ct))).ToList();
        return new ArchiveRestoreResponse { Items = rows };
    }

    /// <summary>Agent pushes an offloaded file back. Writes to the original path only when the SHA-256 matches the stored hash.</summary>
    public async Task<ArchiveRestoreResult> RestoreAsync(Guid evidenceId, Stream file, CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        var row = await cn.QuerySingleOrDefaultAsync<(string? StoragePath, string? StoredSha256, byte ArchiveState)>(new CommandDefinition("""
            SELECT StoragePath, StoredSha256, ArchiveState FROM dbo.AppEvidence WHERE EvidenceID = @evidenceId
            """, new { evidenceId }, cancellationToken: ct));
        if (row.StoragePath is null || row.StoredSha256 is null)
            return new ArchiveRestoreResult { Restored = false, Reason = "Unknown evidence" };
        if (row.ArchiveState != 3)
            return new ArchiveRestoreResult { Restored = false, Reason = "Not awaiting restore" };

        // Read with a hard cap and hash as we go.
        byte[] bytes;
        using (var ms = new MemoryStream())
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await file.ReadAsync(buffer, ct)) > 0)
            {
                ms.Write(buffer, 0, read);
                if (ms.Length > MaxRestoreBytes) return new ArchiveRestoreResult { Restored = false, Reason = "File too large" };
            }
            bytes = ms.ToArray();
        }
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(sha, row.StoredSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            return new ArchiveRestoreResult { Restored = false, Reason = "Checksum mismatch" };

        var path = row.StoragePath.Replace('\\', '/');
        var slash = path.LastIndexOf('/');
        var folder = slash > 0 ? path[..slash] : "";
        var fileName = slash >= 0 ? path[(slash + 1)..] : path;
        using (var src = new MemoryStream(bytes, writable: false))
        {
            var stored = await storage.SaveNamedAsync(folder, fileName, src, ct);
            if (!string.Equals(stored.Sha256, sha, StringComparison.OrdinalIgnoreCase))
                return new ArchiveRestoreResult { Restored = false, Reason = "Store write verification failed" };
        }

        var r = await cn.QuerySingleAsync<(bool Accepted, string Reason)>(new CommandDefinition("dbo.usp_Archive_ConfirmRestored",
            new { EvidenceID = evidenceId, Sha256 = sha }, commandType: CommandType.StoredProcedure, cancellationToken: ct));
        if (!r.Accepted)
        {
            // Roll back the file we just wrote so state and disk stay consistent.
            try { await storage.DeleteAsync(path, ct); } catch (Exception ex) { logger.LogWarning(ex, "Could not roll back restored file {EvidenceId}", evidenceId); }
            return new ArchiveRestoreResult { Restored = false, Reason = r.Reason };
        }
        logger.LogInformation("Evidence {EvidenceId} restored from office archive ({Bytes} bytes)", evidenceId, bytes.Length);
        return new ArchiveRestoreResult { Restored = true, Reason = "Restored" };
    }
}
