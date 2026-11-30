using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;

namespace Orient.DataSync;

/// <summary>
/// Copies evidence image files (the photos) from the Azure evidence store down to the HO folder. The bytes live on
/// disk; AppEvidence only holds the relative StoragePath + hash, so we drive the copy from that table using
/// ReceivedUtc (the moment the binary became available) as an incremental watermark.
/// </summary>
internal static class EvidenceSync
{
    private const string StateTable = "__evidence";

    public static async Task<(long Copied, long Skipped, long Missing)> RunAsync(SqlConnection src, SqlConnection tgt, SyncConfig cfg)
    {
        var e = cfg.Evidence;
        if (string.IsNullOrWhiteSpace(e.SourcePath) || string.IsNullOrWhiteSpace(e.TargetPath))
        {
            Log.Warn("evidence: SourcePath/TargetPath not configured — skipping image copy.");
            return (0, 0, 0);
        }
        if (await ObjectIdAsync(src, "dbo.AppEvidence", cfg) is null)
        {
            Log.Warn("evidence: dbo.AppEvidence not found at source — skipping image copy.");
            return (0, 0, 0);
        }
        // Fail fast if the source store is unreachable, so a down share/credential does NOT advance the
        // watermark past files that were never actually copied.
        if (!Directory.Exists(e.SourcePath))
            throw new DirectoryNotFoundException(
                $"Evidence source path not reachable: {e.SourcePath}. Check the share and the cached credential (cmdkey).");

        Directory.CreateDirectory(e.TargetPath);

        var last = await ReadStateAsync(tgt, cfg);
        long copied = 0, skipped = 0, missing = 0;

        while (true)
        {
            var batch = new List<(string Path, string? Sha, long Size, DateTime Received)>();
            var where = last is null ? "" : "AND ReceivedUtc > @last ";
            await using (var cmd = new SqlCommand(
                $"""
                 SELECT TOP (@batch) StoragePath, StoredSha256, StoredSizeBytes, ReceivedUtc
                 FROM dbo.AppEvidence
                 WHERE ReceivedUtc IS NOT NULL AND StoragePath IS NOT NULL AND FileDeletedUtc IS NULL {where}
                 ORDER BY ReceivedUtc;
                 """, src)
            { CommandTimeout = cfg.CommandTimeoutSeconds })
            {
                cmd.Parameters.Add("@batch", SqlDbType.Int).Value = cfg.BatchSize;
                if (last is not null) cmd.Parameters.Add("@last", SqlDbType.DateTime2).Value = last.Value;
                await using var rd = await cmd.ExecuteReaderAsync();
                while (await rd.ReadAsync())
                    batch.Add((rd.GetString(0),
                              rd.IsDBNull(1) ? null : rd.GetString(1),
                              rd.IsDBNull(2) ? 0 : rd.GetInt64(2),
                              rd.GetDateTime(3)));
            }

            if (batch.Count == 0) break;

            foreach (var row in batch)
            {
                var rel = row.Path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                var srcFile = Path.Combine(e.SourcePath, rel);
                var dstFile = Path.Combine(e.TargetPath, rel);

                if (!File.Exists(srcFile)) { missing++; continue; }
                if (File.Exists(dstFile))
                {
                    var len = new FileInfo(dstFile).Length;
                    if (!e.Overwrite || (row.Size > 0 && len == row.Size)) { skipped++; continue; }
                }

                Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
                File.Copy(srcFile, dstFile, overwrite: true);

                if (e.VerifyHash && row.Sha is { Length: 64 })
                {
                    var actual = await Sha256Async(dstFile);
                    if (!actual.Equals(row.Sha, StringComparison.OrdinalIgnoreCase))
                        Log.Warn($"evidence: hash mismatch for {rel} (expected {row.Sha[..12]}…, got {actual[..12]}…)");
                }
                copied++;
            }

            last = batch[^1].Received;
            await WriteStateAsync(tgt, last.Value, copied, cfg);
            if (batch.Count < cfg.BatchSize) break;
        }

        return (copied, skipped, missing);
    }

    private static async Task<DateTime?> ReadStateAsync(SqlConnection tgt, SyncConfig cfg)
    {
        await using var cmd = new SqlCommand(
            "SELECT WatermarkValue FROM dbo._SyncState WHERE SchemaName = @s AND TableName = @t;", tgt)
        { CommandTimeout = cfg.CommandTimeoutSeconds };
        cmd.Parameters.Add("@s", SqlDbType.NVarChar, 128).Value = cfg.Schema;
        cmd.Parameters.Add("@t", SqlDbType.NVarChar, 128).Value = StateTable;
        var v = await cmd.ExecuteScalarAsync();
        return v is null or DBNull ? null : DateTime.Parse((string)v, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    }

    private static async Task WriteStateAsync(SqlConnection tgt, DateTime received, long copied, SyncConfig cfg)
    {
        await using var cmd = new SqlCommand(
            """
            UPDATE dbo._SyncState
               SET WatermarkColumn = 'ReceivedUtc', WatermarkValue = @wv, LastSyncUtc = SYSUTCDATETIME(), RowsLastSync = @rows
             WHERE SchemaName = @s AND TableName = @t;
            IF @@ROWCOUNT = 0
                INSERT dbo._SyncState (SchemaName, TableName, WatermarkColumn, WatermarkValue, LastSyncUtc, RowsLastSync)
                VALUES (@s, @t, 'ReceivedUtc', @wv, SYSUTCDATETIME(), @rows);
            """, tgt)
        { CommandTimeout = cfg.CommandTimeoutSeconds };
        cmd.Parameters.Add("@s", SqlDbType.NVarChar, 128).Value = cfg.Schema;
        cmd.Parameters.Add("@t", SqlDbType.NVarChar, 128).Value = StateTable;
        cmd.Parameters.Add("@wv", SqlDbType.NVarChar, 64).Value = received.ToString("o", CultureInfo.InvariantCulture);
        cmd.Parameters.Add("@rows", SqlDbType.BigInt).Value = copied;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ObjectIdAsync(SqlConnection cn, string full, SyncConfig cfg)
    {
        await using var cmd = new SqlCommand("SELECT OBJECT_ID(@f, 'U');", cn) { CommandTimeout = cfg.CommandTimeoutSeconds };
        cmd.Parameters.Add("@f", SqlDbType.NVarChar, 512).Value = full;
        var v = await cmd.ExecuteScalarAsync();
        return v is null or DBNull ? null : v;
    }

    private static async Task<string> Sha256Async(string file)
    {
        await using var s = File.OpenRead(file);
        var hash = await SHA256.HashDataAsync(s);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
