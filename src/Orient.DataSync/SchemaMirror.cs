using System.Text;
using Microsoft.Data.SqlClient;

namespace Orient.DataSync;

internal sealed record ColumnInfo(
    string Name, int ColumnId, string TypeName, short MaxLength, byte Precision, byte Scale,
    bool IsNullable, bool IsIdentity, bool IsComputed)
{
    public bool IsRowVersion =>
        TypeName.Equals("timestamp", StringComparison.OrdinalIgnoreCase) ||
        TypeName.Equals("rowversion", StringComparison.OrdinalIgnoreCase);

    /// <summary>SQL type with length/precision, e.g. nvarchar(400), decimal(5,4), datetime2(3).</summary>
    public string TypeDefinition()
    {
        var t = TypeName.ToLowerInvariant();
        return t switch
        {
            "varchar" or "char" or "varbinary" or "binary" =>
                $"{t}({(MaxLength == -1 ? "max" : MaxLength.ToString())})",
            "nvarchar" or "nchar" =>
                $"{t}({(MaxLength == -1 ? "max" : (MaxLength / 2).ToString())})",
            "decimal" or "numeric" => $"{t}({Precision},{Scale})",
            "datetime2" or "datetimeoffset" or "time" => $"{t}({Scale})",
            _ => t
        };
    }
}

internal sealed class TableInfo
{
    public required string Schema { get; init; }
    public required string Name { get; init; }
    public List<ColumnInfo> Columns { get; } = [];
    public List<string> PrimaryKey { get; } = [];
    public long ApproxRows { get; set; }

    public string Full => $"[{Schema}].[{Name}]";
    public string Key => $"{Schema}.{Name}";

    /// <summary>Columns we can actually write: not computed, not rowversion.</summary>
    public IEnumerable<ColumnInfo> Insertable => Columns.Where(c => !c.IsComputed && !c.IsRowVersion);
}

internal static class SchemaMirror
{
    public static async Task<List<TableInfo>> DiscoverAsync(SqlConnection src, SyncConfig cfg)
    {
        var names = new List<(string Schema, string Name)>();
        await using (var cmd = new SqlCommand(
            """
            SELECT s.name, t.name
            FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE s.name = @schema AND t.is_ms_shipped = 0 AND t.name NOT LIKE 'sys%'
            ORDER BY t.name;
            """, src))
        {
            cmd.Parameters.Add("@schema", System.Data.SqlDbType.NVarChar, 128).Value = cfg.Schema;
            await using var rd = await cmd.ExecuteReaderAsync();
            while (await rd.ReadAsync()) names.Add((rd.GetString(0), rd.GetString(1)));
        }

        var include = new HashSet<string>(cfg.IncludeTables, StringComparer.OrdinalIgnoreCase);
        var exclude = new HashSet<string>(cfg.ExcludeTables, StringComparer.OrdinalIgnoreCase);

        var result = new List<TableInfo>();
        foreach (var (schema, name) in names)
        {
            if (include.Count > 0 && !include.Contains(name)) continue;
            if (exclude.Contains(name)) continue;
            if (cfg.TableOverrides.TryGetValue(name, out var ov) && ov.Skip == true) continue;

            var ti = new TableInfo { Schema = schema, Name = name };
            await LoadColumnsAsync(src, ti, cfg.CommandTimeoutSeconds);
            await LoadPrimaryKeyAsync(src, ti, cfg.CommandTimeoutSeconds);
            ti.ApproxRows = await ApproxRowsAsync(src, ti, cfg.CommandTimeoutSeconds);
            result.Add(ti);
        }
        return result;
    }

    private static async Task LoadColumnsAsync(SqlConnection cn, TableInfo ti, int timeout)
    {
        await using var cmd = new SqlCommand(
            """
            SELECT c.name, c.column_id, ty.name, c.max_length, c.precision, c.scale,
                   c.is_nullable, c.is_identity, c.is_computed
            FROM sys.columns c
            JOIN sys.types ty ON ty.user_type_id = c.user_type_id
            WHERE c.object_id = OBJECT_ID(@full)
            ORDER BY c.column_id;
            """, cn) { CommandTimeout = timeout };
        cmd.Parameters.Add("@full", System.Data.SqlDbType.NVarChar, 512).Value = ti.Full;
        await using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync())
            ti.Columns.Add(new ColumnInfo(
                rd.GetString(0), rd.GetInt32(1), rd.GetString(2), rd.GetInt16(3),
                rd.GetByte(4), rd.GetByte(5), rd.GetBoolean(6), rd.GetBoolean(7), rd.GetBoolean(8)));
    }

    private static async Task LoadPrimaryKeyAsync(SqlConnection cn, TableInfo ti, int timeout)
    {
        await using var cmd = new SqlCommand(
            """
            SELECT col.name
            FROM sys.key_constraints kc
            JOIN sys.index_columns ic ON ic.object_id = kc.parent_object_id AND ic.index_id = kc.unique_index_id
            JOIN sys.columns col ON col.object_id = ic.object_id AND col.column_id = ic.column_id
            WHERE kc.parent_object_id = OBJECT_ID(@full) AND kc.type = 'PK'
            ORDER BY ic.key_ordinal;
            """, cn) { CommandTimeout = timeout };
        cmd.Parameters.Add("@full", System.Data.SqlDbType.NVarChar, 512).Value = ti.Full;
        await using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync()) ti.PrimaryKey.Add(rd.GetString(0));
    }

    private static async Task<long> ApproxRowsAsync(SqlConnection cn, TableInfo ti, int timeout)
    {
        await using var cmd = new SqlCommand(
            "SELECT ISNULL(SUM(p.rows), 0) FROM sys.partitions p WHERE p.object_id = OBJECT_ID(@full) AND p.index_id IN (0, 1);",
            cn) { CommandTimeout = timeout };
        cmd.Parameters.Add("@full", System.Data.SqlDbType.NVarChar, 512).Value = ti.Full;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0L);
    }

    /// <summary>
    /// Makes the target match the source shape: creates the table if missing, adds any column that appeared at
    /// source, and reports columns that only exist at target (dropped at source — kept, never dropped here).
    /// Returns the set of target column names and the identity column (if any) for IDENTITY_INSERT.
    /// </summary>
    public static async Task<TargetShape> EnsureTargetAsync(SqlConnection tgt, TableInfo src, SyncConfig cfg)
    {
        var exists = await ObjectExistsAsync(tgt, src.Full, cfg.CommandTimeoutSeconds);
        if (!exists)
        {
            if (!cfg.CreateMissingTables)
                throw new InvalidOperationException($"{src.Full} is missing at target and CreateMissingTables is off.");
            await CreateTableAsync(tgt, src, cfg.CommandTimeoutSeconds);
        }

        var targetCols = await LoadTargetColumnsAsync(tgt, src.Full, cfg.CommandTimeoutSeconds);

        if (exists && cfg.AddMissingColumns)
        {
            foreach (var c in src.Insertable)
            {
                if (targetCols.ContainsKey(c.Name)) continue;
                // A new column on an existing table must be nullable (existing rows have no value for it).
                var ddl = $"ALTER TABLE {src.Full} ADD [{c.Name}] {c.TypeDefinition()} NULL;";
                await ExecAsync(tgt, ddl, cfg.CommandTimeoutSeconds);
                Log.Info($"  + column {src.Name}.{c.Name} {c.TypeDefinition()} added at target");
                targetCols[c.Name] = false;
            }
        }

        var identity = targetCols.FirstOrDefault(kv => kv.Value).Key;
        return new TargetShape(new HashSet<string>(targetCols.Keys, StringComparer.OrdinalIgnoreCase), identity);
    }

    private static async Task CreateTableAsync(SqlConnection tgt, TableInfo src, int timeout)
    {
        var sb = new StringBuilder();
        sb.Append($"CREATE TABLE {src.Full} (\n");
        var cols = src.Insertable.ToList();
        for (var i = 0; i < cols.Count; i++)
        {
            var c = cols[i];
            // Identity source columns become plain columns in the mirror so values copy without IDENTITY_INSERT.
            sb.Append($"    [{c.Name}] {c.TypeDefinition()} {(c.IsNullable ? "NULL" : "NOT NULL")}");
            sb.Append(i < cols.Count - 1 || src.PrimaryKey.Count > 0 ? ",\n" : "\n");
        }
        if (src.PrimaryKey.Count > 0)
        {
            var pk = string.Join(", ", src.PrimaryKey.Select(p => $"[{p}]"));
            sb.Append($"    CONSTRAINT [PK_sync_{src.Name}] PRIMARY KEY ({pk})\n");
        }
        sb.Append(");");
        await ExecAsync(tgt, sb.ToString(), timeout);
        Log.Info($"  * created table {src.Full}");
    }

    private static async Task<Dictionary<string, bool>> LoadTargetColumnsAsync(SqlConnection cn, string full, int timeout)
    {
        var map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase); // name -> is_identity
        await using var cmd = new SqlCommand(
            "SELECT name, is_identity FROM sys.columns WHERE object_id = OBJECT_ID(@full);",
            cn) { CommandTimeout = timeout };
        cmd.Parameters.Add("@full", System.Data.SqlDbType.NVarChar, 512).Value = full;
        await using var rd = await cmd.ExecuteReaderAsync();
        while (await rd.ReadAsync()) map[rd.GetString(0)] = rd.GetBoolean(1);
        return map;
    }

    private static async Task<bool> ObjectExistsAsync(SqlConnection cn, string full, int timeout)
    {
        await using var cmd = new SqlCommand("SELECT OBJECT_ID(@full, 'U');", cn) { CommandTimeout = timeout };
        cmd.Parameters.Add("@full", System.Data.SqlDbType.NVarChar, 512).Value = full;
        return await cmd.ExecuteScalarAsync() is not (null or DBNull);
    }

    internal static async Task ExecAsync(SqlConnection cn, string sql, int timeout, SqlTransaction? tx = null)
    {
        await using var cmd = new SqlCommand(sql, cn, tx) { CommandTimeout = timeout };
        await cmd.ExecuteNonQueryAsync();
    }
}

internal sealed record TargetShape(HashSet<string> Columns, string? IdentityColumn);
