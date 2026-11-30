using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Orient.DataSync;

internal enum CopyMode { Full, Incremental }

internal sealed record TableResult(string Table, CopyMode Mode, long Rows, long Ms, string? Note = null);

internal static class DataCopier
{
    public static async Task EnsureSyncStateAsync(SqlConnection tgt, int timeout) =>
        await SchemaMirror.ExecAsync(tgt,
            """
            IF OBJECT_ID(N'dbo._SyncState', N'U') IS NULL
            CREATE TABLE dbo._SyncState
            (
                SchemaName      sysname        NOT NULL,
                TableName       sysname        NOT NULL,
                WatermarkColumn sysname        NULL,
                WatermarkValue  nvarchar(64)   NULL,
                LastSyncUtc     datetime2(3)   NULL,
                RowsLastSync    bigint         NULL,
                CONSTRAINT PK__SyncState PRIMARY KEY (SchemaName, TableName)
            );
            """, timeout);

    public static async Task<TableResult> CopyTableAsync(SqlConnection src, SqlConnection tgt, TableInfo t, TargetShape target, SyncConfig cfg)
    {
        var started = Environment.TickCount64;

        // Columns that exist on both sides and that we can write.
        var cols = t.Insertable.Where(c => target.Columns.Contains(c.Name)).ToList();
        if (cols.Count == 0) return new TableResult(t.Key, CopyMode.Full, 0, 0, "no common columns");
        var colList = string.Join(", ", cols.Select(c => $"[{c.Name}]"));

        cfg.TableOverrides.TryGetValue(t.Name, out var ov);
        var wm = ChooseWatermark(t, cols, cfg, ov);
        var hasPk = t.PrimaryKey.Count > 0 && t.PrimaryKey.All(p => target.Columns.Contains(p));

        // Columns whose LOCAL value must survive a refresh (in-house approval decisions). Only applied when the
        // table has a PK (so we can match rows) and the column is actually copied.
        var preserve = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (hasPk && cfg.PreserveColumns.TryGetValue(t.Name, out var keep))
            foreach (var c in cols) if (keep.Contains(c.Name, StringComparer.OrdinalIgnoreCase)) preserve.Add(c.Name);

        var appendOnly = cfg.InsertOnlyAllTables || cfg.AppendOnlyTables.Contains(t.Name, StringComparer.OrdinalIgnoreCase);
        var mode = DecideMode(t, cfg, ov, wm, hasPk);

        // Fresh staging table shaped like the copied columns, all nullable.
        var stageCols = string.Join(",\n    ", cols.Select(c => $"[{c.Name}] {c.TypeDefinition()} NULL"));
        await SchemaMirror.ExecAsync(tgt, "IF OBJECT_ID('tempdb..#stage') IS NOT NULL DROP TABLE #stage;", cfg.CommandTimeoutSeconds);
        await SchemaMirror.ExecAsync(tgt, $"CREATE TABLE #stage (\n    {stageCols}\n);", cfg.CommandTimeoutSeconds);

        long rows;
        string? note = null;
        if (mode == CopyMode.Incremental)
            rows = await IncrementalAsync(src, tgt, t, target, cfg, colList, cols, wm!, preserve, appendOnly);
        else
        {
            rows = await FullAsync(src, tgt, t, target, cfg, colList, cols, hasPk, preserve, appendOnly);
            if (!hasPk) note = "no PK: full replace";
        }

        await SchemaMirror.ExecAsync(tgt, "IF OBJECT_ID('tempdb..#stage') IS NOT NULL DROP TABLE #stage;", cfg.CommandTimeoutSeconds);
        if (appendOnly) note = (note is null ? "" : note + "; ") + "append-only";
        if (preserve.Count > 0) note = (note is null ? "" : note + "; ") + $"preserved {string.Join(",", preserve)}";
        return new TableResult(t.Key, mode, rows, Environment.TickCount64 - started, note);
    }

    /// <summary>Read-only decision used by --dry-run (assumes the target will mirror the source shape).</summary>
    public static (CopyMode Mode, string? Watermark) Plan(TableInfo t, SyncConfig cfg)
    {
        var cols = t.Insertable.ToList();
        cfg.TableOverrides.TryGetValue(t.Name, out var ov);
        var wm = ChooseWatermark(t, cols, cfg, ov);
        return (DecideMode(t, cfg, ov, wm, t.PrimaryKey.Count > 0), wm?.Name);
    }

    // ---- mode / watermark selection ------------------------------------------------------------

    private static ColumnInfo? ChooseWatermark(TableInfo t, List<ColumnInfo> cols, SyncConfig cfg, TableOverride? ov)
    {
        if (ov?.WatermarkColumn is { Length: > 0 } forced)
            return cols.FirstOrDefault(c => c.Name.Equals(forced, StringComparison.OrdinalIgnoreCase) && IsUsable(c));
        foreach (var pref in cfg.WatermarkColumnPreference)
        {
            var c = cols.FirstOrDefault(x => x.Name.Equals(pref, StringComparison.OrdinalIgnoreCase) && IsUsable(x));
            if (c is not null) return c;
        }
        return null;
    }

    private static bool IsUsable(ColumnInfo c) => c.TypeName.ToLowerInvariant() switch
    {
        "bigint" or "int" or "smallint" or "tinyint" or
        "datetime2" or "datetime" or "smalldatetime" or "date" or "datetimeoffset" => true,
        _ => false
    };

    private static CopyMode DecideMode(TableInfo t, SyncConfig cfg, TableOverride? ov, ColumnInfo? wm, bool hasPk)
    {
        if (cfg.ForceFullMode) return CopyMode.Full;    // push/DR: no watermark or state needed
        if (!hasPk) return CopyMode.Full;               // can't upsert incrementally without a key
        if (ov?.FullReload == true) return CopyMode.Full;
        if (wm is null) return CopyMode.Full;           // nothing to track changes by
        if (ov?.FullReload == false) return CopyMode.Incremental;
        return t.ApproxRows > cfg.FullReloadMaxRows ? CopyMode.Incremental : CopyMode.Full;
    }

    // ---- full refresh --------------------------------------------------------------------------

    private static async Task<long> FullAsync(SqlConnection src, SqlConnection tgt, TableInfo t, TargetShape target,
        SyncConfig cfg, string colList, List<ColumnInfo> cols, bool hasPk, HashSet<string> preserve, bool appendOnly)
    {
        await BulkIntoStageAsync(src, tgt, $"SELECT {colList} FROM {t.Full};", null, cols, cfg);
        var rows = await ScalarLongAsync(tgt, "SELECT COUNT_BIG(*) FROM #stage;", cfg.CommandTimeoutSeconds);

        await using var tx = (SqlTransaction)await tgt.BeginTransactionAsync();
        try
        {
            if (hasPk)
            {
                await WriteStageAsync(tgt, t, target, cols, colList, preserve, appendOnly, cfg, tx);
                if (cfg.PropagateDeletes && !appendOnly)
                    await SchemaMirror.ExecAsync(tgt, $"DELETE t FROM {t.Full} t WHERE NOT EXISTS (SELECT 1 FROM #stage s WHERE {PkJoin(t)});", cfg.CommandTimeoutSeconds, tx);
            }
            else
            {
                await SchemaMirror.ExecAsync(tgt, $"DELETE FROM {t.Full};", cfg.CommandTimeoutSeconds, tx);
                await InsertFromStageAsync(tgt, t, target, colList, cfg, tx, onlyNew: false);
            }
            if (cfg.TrackState) await UpdateStateAsync(tgt, t, null, null, rows, cfg, tx);
            await tx.CommitAsync();
        }
        catch { await tx.RollbackAsync(); throw; }
        return rows;
    }

    // ---- incremental ---------------------------------------------------------------------------

    private static async Task<long> IncrementalAsync(SqlConnection src, SqlConnection tgt, TableInfo t, TargetShape target,
        SyncConfig cfg, string colList, List<ColumnInfo> cols, ColumnInfo wm, HashSet<string> preserve, bool appendOnly)
    {
        var last = await ReadWatermarkAsync(tgt, t, cfg);
        long total = 0;
        while (true)
        {
            await SchemaMirror.ExecAsync(tgt, "TRUNCATE TABLE #stage;", cfg.CommandTimeoutSeconds);

            var where = last is null ? "" : $"WHERE [{wm.Name}] > @last ";
            var sql = $"SELECT TOP (@batch) {colList} FROM {t.Full} {where}ORDER BY [{wm.Name}];";
            var batchRows = await BulkIntoStageAsync(src, tgt, sql, cmd =>
            {
                cmd.Parameters.Add("@batch", SqlDbType.Int).Value = cfg.BatchSize;
                if (last is not null) cmd.Parameters.Add(WmParam(wm, last));
            }, cols, cfg);

            if (batchRows == 0) break;

            await using (var tx = (SqlTransaction)await tgt.BeginTransactionAsync())
            {
                try
                {
                    await WriteStageAsync(tgt, t, target, cols, colList, preserve, appendOnly, cfg, tx);
                    await tx.CommitAsync();
                }
                catch { await tx.RollbackAsync(); throw; }
            }

            total += batchRows;
            var maxWm = await ScalarAsync(tgt, $"SELECT MAX([{wm.Name}]) FROM #stage;", cfg.CommandTimeoutSeconds);
            if (maxWm is null or DBNull) break;
            last = Format(maxWm);
            if (batchRows < cfg.BatchSize) break;
        }

        if (cfg.TrackState)
            await using (var tx = (SqlTransaction)await tgt.BeginTransactionAsync())
            {
                try { await UpdateStateAsync(tgt, t, wm.Name, last, total, cfg, tx); await tx.CommitAsync(); }
                catch { await tx.RollbackAsync(); throw; }
            }
        return total;
    }

    // ---- shared helpers ------------------------------------------------------------------------

    private static async Task<long> BulkIntoStageAsync(SqlConnection src, SqlConnection tgt, string sourceSql,
        Action<SqlCommand>? bind, List<ColumnInfo> cols, SyncConfig cfg)
    {
        await using var scmd = new SqlCommand(sourceSql, src) { CommandTimeout = cfg.CommandTimeoutSeconds };
        bind?.Invoke(scmd);
        await using var reader = await scmd.ExecuteReaderAsync();
        using var bulk = new SqlBulkCopy(tgt, SqlBulkCopyOptions.KeepNulls, null)
        {
            DestinationTableName = "#stage",
            BatchSize = cfg.BatchSize,
            BulkCopyTimeout = cfg.CommandTimeoutSeconds
        };
        foreach (var c in cols) bulk.ColumnMappings.Add(c.Name, c.Name);
        await bulk.WriteToServerAsync(reader);
        return await ScalarLongAsync(tgt, "SELECT COUNT_BIG(*) FROM #stage;", cfg.CommandTimeoutSeconds);
    }

    /// <summary>
    /// Applies #stage to the target by primary key. With no preserved columns this is a plain upsert
    /// (delete the matching rows, insert them fresh). With preserved columns, existing rows are UPDATEd on the
    /// non-preserved columns only (so local review decisions survive) and only genuinely new rows are inserted.
    /// </summary>
    private static async Task WriteStageAsync(SqlConnection tgt, TableInfo t, TargetShape target,
        List<ColumnInfo> cols, string colList, HashSet<string> preserve, bool appendOnly, SyncConfig cfg, SqlTransaction tx)
    {
        // Append-only (trigger-protected) tables: never delete or update, only insert rows we don't have yet.
        if (appendOnly)
        {
            await InsertFromStageAsync(tgt, t, target, colList, cfg, tx, onlyNew: true);
            return;
        }

        if (preserve.Count == 0)
        {
            await SchemaMirror.ExecAsync(tgt, $"DELETE t FROM {t.Full} t INNER JOIN #stage s ON {PkJoin(t)};", cfg.CommandTimeoutSeconds, tx);
            await InsertFromStageAsync(tgt, t, target, colList, cfg, tx, onlyNew: false);
            return;
        }

        // Preserve path: UPDATE existing rows on the non-preserved columns only. Identity columns can't be
        // updated, and PK/preserve columns must not change, so all three are excluded from the SET list.
        var pk = new HashSet<string>(t.PrimaryKey, StringComparer.OrdinalIgnoreCase);
        var identity = target.IdentityColumn;
        var setCols = cols.Where(c => !pk.Contains(c.Name) && !preserve.Contains(c.Name)
                                      && !c.Name.Equals(identity, StringComparison.OrdinalIgnoreCase)).ToList();
        if (setCols.Count > 0)
        {
            var setClause = string.Join(", ", setCols.Select(c => $"t.[{c.Name}] = s.[{c.Name}]"));
            await SchemaMirror.ExecAsync(tgt,
                $"UPDATE t SET {setClause} FROM {t.Full} t INNER JOIN #stage s ON {PkJoin(t)};", cfg.CommandTimeoutSeconds, tx);
        }
        await InsertFromStageAsync(tgt, t, target, colList, cfg, tx, onlyNew: true);
    }

    private static async Task InsertFromStageAsync(SqlConnection tgt, TableInfo t, TargetShape target, string colList, SyncConfig cfg, SqlTransaction tx, bool onlyNew)
    {
        var usesIdentity = target.IdentityColumn is { Length: > 0 } id
                           && t.Insertable.Any(c => c.Name.Equals(id, StringComparison.OrdinalIgnoreCase));
        var where = onlyNew ? $" WHERE NOT EXISTS (SELECT 1 FROM {t.Full} t WHERE {PkJoin(t)})" : "";
        var insert = $"INSERT INTO {t.Full} ({colList}) SELECT {colList} FROM #stage s{where};";
        var sql = usesIdentity
            ? $"SET IDENTITY_INSERT {t.Full} ON;\n{insert}\nSET IDENTITY_INSERT {t.Full} OFF;"
            : insert;
        await SchemaMirror.ExecAsync(tgt, sql, cfg.CommandTimeoutSeconds, tx);
    }

    private static string PkJoin(TableInfo t) =>
        string.Join(" AND ", t.PrimaryKey.Select(p => $"t.[{p}] = s.[{p}]"));

    private static async Task<string?> ReadWatermarkAsync(SqlConnection tgt, TableInfo t, SyncConfig cfg)
    {
        await using var cmd = new SqlCommand(
            "SELECT WatermarkValue FROM dbo._SyncState WHERE SchemaName = @s AND TableName = @t;", tgt)
        { CommandTimeout = cfg.CommandTimeoutSeconds };
        cmd.Parameters.Add("@s", SqlDbType.NVarChar, 128).Value = t.Schema;
        cmd.Parameters.Add("@t", SqlDbType.NVarChar, 128).Value = t.Name;
        var v = await cmd.ExecuteScalarAsync();
        return v is null or DBNull ? null : (string)v;
    }

    private static async Task UpdateStateAsync(SqlConnection tgt, TableInfo t, string? wmCol, string? wmVal, long rows, SyncConfig cfg, SqlTransaction tx)
    {
        await using var cmd = new SqlCommand(
            """
            UPDATE dbo._SyncState
               SET WatermarkColumn = @wc, WatermarkValue = @wv, LastSyncUtc = SYSUTCDATETIME(), RowsLastSync = @rows
             WHERE SchemaName = @s AND TableName = @t;
            IF @@ROWCOUNT = 0
                INSERT dbo._SyncState (SchemaName, TableName, WatermarkColumn, WatermarkValue, LastSyncUtc, RowsLastSync)
                VALUES (@s, @t, @wc, @wv, SYSUTCDATETIME(), @rows);
            """, tgt, tx)
        { CommandTimeout = cfg.CommandTimeoutSeconds };
        cmd.Parameters.Add("@s", SqlDbType.NVarChar, 128).Value = t.Schema;
        cmd.Parameters.Add("@t", SqlDbType.NVarChar, 128).Value = t.Name;
        cmd.Parameters.Add("@wc", SqlDbType.NVarChar, 128).Value = (object?)wmCol ?? DBNull.Value;
        cmd.Parameters.Add("@wv", SqlDbType.NVarChar, 64).Value = (object?)wmVal ?? DBNull.Value;
        cmd.Parameters.Add("@rows", SqlDbType.BigInt).Value = rows;
        await cmd.ExecuteNonQueryAsync();
    }

    private static SqlParameter WmParam(ColumnInfo wm, string last)
    {
        var p = new SqlParameter("@last", SqlTypeFor(wm.TypeName));
        p.Value = wm.TypeName.ToLowerInvariant() switch
        {
            "bigint" => long.Parse(last, CultureInfo.InvariantCulture),
            "int" or "smallint" or "tinyint" => int.Parse(last, CultureInfo.InvariantCulture),
            "datetimeoffset" => DateTimeOffset.Parse(last, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            _ => DateTime.Parse(last, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
        };
        return p;
    }

    private static SqlDbType SqlTypeFor(string typeName) => typeName.ToLowerInvariant() switch
    {
        "bigint" => SqlDbType.BigInt,
        "int" => SqlDbType.Int,
        "smallint" => SqlDbType.SmallInt,
        "tinyint" => SqlDbType.TinyInt,
        "datetime2" => SqlDbType.DateTime2,
        "datetime" or "smalldatetime" => SqlDbType.DateTime,
        "date" => SqlDbType.Date,
        "datetimeoffset" => SqlDbType.DateTimeOffset,
        _ => SqlDbType.NVarChar
    };

    private static string Format(object v) => v switch
    {
        DateTime dt => dt.ToString("o", CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.ToString("o", CultureInfo.InvariantCulture),
        _ => Convert.ToString(v, CultureInfo.InvariantCulture)!
    };

    private static async Task<object?> ScalarAsync(SqlConnection cn, string sql, int timeout)
    {
        await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = timeout };
        return await cmd.ExecuteScalarAsync();
    }

    private static async Task<long> ScalarLongAsync(SqlConnection cn, string sql, int timeout) =>
        Convert.ToInt64(await ScalarAsync(cn, sql, timeout) ?? 0L);
}
