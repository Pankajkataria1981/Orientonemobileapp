using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.SqlClient;

namespace Orient.DataSync;

/// <summary>
/// All runtime settings for the HO downloader. Everything lives in appsettings.json so the behaviour can be
/// changed without rebuilding the exe. Connection strings and paths may use "env:VAR_NAME" to pull the real value
/// from an environment variable (keeps passwords out of the file) and support %VAR% expansion.
/// </summary>
internal sealed class SyncConfig
{
    // --- Connections (Azure = source, local HO PC = target). Point the host at the Azure public IP or the
    //     Tailscale IP; it is just a connection string, so both work with no code change. ---
    public string SourceConnectionString { get; set; } = "";
    public string TargetConnectionString { get; set; } = "";

    // --- Target database bootstrap (optional) ---
    public string? CreateTargetDatabase { get; set; }      // e.g. "OrientOneMirror"; created if missing, then used
    public bool DisableTargetForeignKeys { get; set; } = true; // needed only when target already has the full app schema

    // --- Failover / DR ---
    // Mirror  = normal: pull Azure -> local each cycle.
    // Standby = this PC is live (Azure down): the pull is PAUSED so phone uploads into the local DB are not overwritten.
    public string Mode { get; set; } = "Mirror";
    // A WRITE login on Azure, used only by the 'push' command to send locally-captured rows back up on recovery.
    public string? AzureWriteConnectionString { get; set; }
    // Insert-only, GUID-keyed field tables that 'push' sends local -> Azure (never master/config, never overwrites Azure).
    public List<string> PushTables { get; set; } =
    [
        "AppFuelTransaction", "AppFuelOCRResult", "AppFuelFraudAlert", "AppEvidence", "AppVerificationResult",
        "AppAttendance", "AppDutySession", "AppVisitMaster", "AppVisitActivity",
        "AppEmployeeGPSLog", "AppGPSUploadBatch", "AppGeoEvent"
    ];

    // Runtime flags (not usually set in the file) that the 'push' path turns on.
    public bool InsertOnlyAllTables { get; set; }          // every table is insert-new-only (no update/delete)
    public bool ForceFullMode { get; set; }                // never go incremental (no watermark/state needed)
    public bool TrackState { get; set; } = true;           // write dbo._SyncState on the target

    // --- Scheduling (loop mode) ---
    public int IntervalSeconds { get; set; } = 900;        // 15 min

    // --- Copy behaviour ---
    public string Schema { get; set; } = "dbo";
    public int CommandTimeoutSeconds { get; set; } = 600;
    public int BatchSize { get; set; } = 5000;
    public long FullReloadMaxRows { get; set; } = 100_000; // tables at/below this are fully refreshed each cycle (catches updates); larger tables go incremental
    public bool PropagateDeletes { get; set; } = false;    // on full-reload tables only; off by default so approvals never vanish
    public bool CreateMissingTables { get; set; } = true;  // auto-create a table that appears at source
    public bool AddMissingColumns { get; set; } = true;    // auto-add a column that appears at source

    // First match present in the table is used as the incremental watermark. Prefer a "modified" column (catches
    // updates) over an insert-only id. A table with none of these is always fully refreshed.
    public List<string> WatermarkColumnPreference { get; set; } =
    [
        "ModifiedUtc", "UpdatedUtc", "LastModifiedUtc", "ChangedUtc", "RowVersion",
        "RowNo", "CreatedUtc", "DeclaredUtc", "ReceivedUtc"
    ];

    public List<string> IncludeTables { get; set; } = [];  // empty = every table in the schema
    public List<string> ExcludeTables { get; set; } = ["AppSchemaVersion", "_SyncState"];
    public Dictionary<string, TableOverride> TableOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Per-table columns whose LOCAL value must survive a refresh — the in-house approval decisions. The sync
    // updates every other column from the source but leaves these untouched on rows that already exist locally.
    public Dictionary<string, List<string>> PreserveColumns { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Tables the schema makes append-only (INSTEAD OF UPDATE/DELETE triggers, or ledgers): copy INSERT-new-only,
    // never update or delete, or the trigger rejects the write.
    public List<string> AppendOnlyTables { get; set; } =
    [
        "AppAuditLog", "AppAuditEvent", "AppAuditArchiveCheckpoint", "AppAuditEventHead",
        "AppAlertResolution", "AppLeaveAudit", "AppLeaveBalanceLedger"
    ];

    public EvidenceConfig Evidence { get; set; } = new();

    public static SyncConfig Load(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"Config file not found: {path}");
        var opts = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };
        var cfg = JsonSerializer.Deserialize<SyncConfig>(File.ReadAllText(path), opts)
                  ?? throw new InvalidOperationException("appsettings.json is empty or invalid.");
        cfg.SourceConnectionString = Resolve(cfg.SourceConnectionString);
        cfg.TargetConnectionString = Resolve(cfg.TargetConnectionString);
        if (!string.IsNullOrWhiteSpace(cfg.AzureWriteConnectionString))
            cfg.AzureWriteConnectionString = Resolve(cfg.AzureWriteConnectionString);
        cfg.Evidence.SourcePath = Resolve(cfg.Evidence.SourcePath);
        cfg.Evidence.TargetPath = Resolve(cfg.Evidence.TargetPath);
        return cfg;
    }

    /// <summary>"env:NAME" -> environment variable NAME; otherwise %VAR% expansion on the literal.</summary>
    public static string Resolve(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;
        if (value.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
        {
            var name = value[4..].Trim();
            return Environment.GetEnvironmentVariable(name)
                   ?? throw new InvalidOperationException($"Environment variable '{name}' (referenced by config) is not set.");
        }
        return Environment.ExpandEnvironmentVariables(value);
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(SourceConnectionString)) throw new InvalidOperationException("SourceConnectionString is required.");
        if (string.IsNullOrWhiteSpace(TargetConnectionString)) throw new InvalidOperationException("TargetConnectionString is required.");
        _ = new SqlConnectionStringBuilder(SourceConnectionString);
        _ = new SqlConnectionStringBuilder(TargetConnectionString);
        if (BatchSize < 1) BatchSize = 1;
        if (IntervalSeconds < 10) IntervalSeconds = 10;
    }

    public static string Describe(string connectionString)
    {
        var b = new SqlConnectionStringBuilder(connectionString);
        return $"{b.DataSource} / {(string.IsNullOrEmpty(b.InitialCatalog) ? "(no db)" : b.InitialCatalog)}";
    }
}

internal sealed class TableOverride
{
    public string? WatermarkColumn { get; set; } // force this column as the incremental watermark
    public bool? FullReload { get; set; }        // true = always full refresh; false = force incremental if a watermark exists
    public bool? Skip { get; set; }              // true = never sync this table
}

internal sealed class EvidenceConfig
{
    public bool Enabled { get; set; } = true;
    public string SourcePath { get; set; } = ""; // Azure evidence store, reachable as a share/mounted path over Tailscale (UNC ok)
    public string TargetPath { get; set; } = ""; // local HO evidence folder
    public bool Overwrite { get; set; } = false; // re-copy when the local file's size differs from the source record
    public bool VerifyHash { get; set; } = false; // SHA-256 the copied file against AppEvidence.StoredSha256
}
