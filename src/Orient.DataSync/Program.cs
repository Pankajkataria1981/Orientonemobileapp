using Microsoft.Data.SqlClient;
using Orient.DataSync;

// =====================================================================================================
// Orient.DataSync — pulls the OrientOne SQL data and evidence images from the Azure server down to the
// HO (in-house) server, on a schedule. Catalog-driven: new tables and new columns are picked up
// automatically; dropped columns are tolerated. All behaviour is in appsettings.json.
//
//   Orient.DataSync [run] [--config <path>] [--once | --loop] [--interval <sec>]
//                   [--tables A,B,C] [--data-only] [--evidence-only] [--no-evidence] [--dry-run]
//
// Exit code: 0 all clean, 1 one or more tables failed, 2 usage/config error.
// =====================================================================================================

var cli = Cli.Parse(args);
if (cli.Help) { Cli.PrintUsage(); return 0; }

SyncConfig cfg;
try
{
    var path = cli.ConfigPath ?? Path.Combine(AppContext.BaseDirectory, "appsettings.json");
    cfg = SyncConfig.Load(path);
    if (cli.Tables is { Count: > 0 }) cfg.IncludeTables = cli.Tables;
    if (cli.Interval is { } iv) cfg.IntervalSeconds = iv;
    if (cli.NoEvidence) cfg.Evidence.Enabled = false;
    cfg.Validate();
    Log.Info($"source {SyncConfig.Describe(cfg.SourceConnectionString)}  ->  target {SyncConfig.Describe(cfg.TargetConnectionString)}");
}
catch (Exception ex)
{
    Log.Error(ex.Message);
    return 2;
}

var mode = (cli.ModeOverride ?? cfg.Mode ?? "Mirror").Trim();

if (cli.Push)
{
    // Recovery: send locally-captured rows UP to Azure (insert-only, GUID-safe, never overwrites Azure).
    if (string.IsNullOrWhiteSpace(cfg.AzureWriteConnectionString))
    {
        Log.Error("push needs AzureWriteConnectionString (a WRITE login on Azure) in the config.");
        return 2;
    }
    cfg.InsertOnlyAllTables = true;
    cfg.ForceFullMode = true;
    cfg.TrackState = false;
    cfg.Evidence.Enabled = false;
    if (cli.Tables is not { Count: > 0 }) cfg.IncludeTables = cfg.PushTables;
    Log.Info($"PUSH (local -> Azure, insert-only): {SyncConfig.Describe(cfg.TargetConnectionString)}  ->  {SyncConfig.Describe(cfg.AzureWriteConnectionString!)}");
    try { return await RunCycleAsync(cfg, cli, reverse: true); }
    catch (Exception ex) { Log.Error($"push failed: {ex.Message}"); return 1; }
}

if (mode.Equals("Standby", StringComparison.OrdinalIgnoreCase))
{
    Log.Info("mode Standby: this PC is the live server; the Azure -> local pull is PAUSED so local uploads are not overwritten.");
    return 0;
}

if (cfg.CreateTargetDatabase is { Length: > 0 } dbName)
{
    try { cfg.TargetConnectionString = await Bootstrap.EnsureTargetDatabaseAsync(cfg.TargetConnectionString, dbName); }
    catch (Exception ex) { Log.Error($"could not create target database '{dbName}': {ex.Message}"); return 2; }
}

var worstExit = 0;
do
{
    try
    {
        var exit = await RunCycleAsync(cfg, cli, reverse: false);
        worstExit = Math.Max(worstExit, exit);
    }
    catch (Exception ex)
    {
        Log.Error($"cycle failed: {ex.Message}");
        worstExit = 1;
    }

    if (cli.Loop)
    {
        Log.Info($"sleeping {cfg.IntervalSeconds}s …");
        await Task.Delay(TimeSpan.FromSeconds(cfg.IntervalSeconds));
    }
} while (cli.Loop);

return worstExit;

// -----------------------------------------------------------------------------------------------------

static async Task<int> RunCycleAsync(SyncConfig cfg, Cli cli, bool reverse)
{
    var sw = Environment.TickCount64;
    // reverse (push): read from local, write to the Azure WRITE connection.
    var srcCs = reverse ? cfg.TargetConnectionString : cfg.SourceConnectionString;
    var tgtCs = reverse ? cfg.AzureWriteConnectionString! : cfg.TargetConnectionString;
    await using var src = new SqlConnection(srcCs);
    await using var tgt = new SqlConnection(tgtCs);
    await src.OpenAsync();
    await tgt.OpenAsync();

    if (cfg.TrackState) await DataCopier.EnsureSyncStateAsync(tgt, cfg.CommandTimeoutSeconds);

    var tables = await SchemaMirror.DiscoverAsync(src, cfg);
    Log.Info($"discovered {tables.Count} table(s) in [{cfg.Schema}]");

    if (cli.DryRun)
    {
        foreach (var t in tables)
        {
            var (mode, wm) = DataCopier.Plan(t, cfg);
            Log.Info($"  plan {t.Key,-40} rows≈{t.ApproxRows,-10} {mode,-11} wm={wm ?? "-"} pk={(t.PrimaryKey.Count > 0 ? string.Join("+", t.PrimaryKey) : "none")}");
        }
        Log.Info("dry-run: nothing copied.");
        return 0;
    }

    var errors = 0;
    if (!cli.EvidenceOnly)
    {
        // Never touch foreign keys on Azure during a push (insert-only needs none).
        var disabled = reverse ? 0 : await Fk.DisableAsync(tgt, cfg);
        if (disabled > 0) Log.Info($"disabled {disabled} target foreign key(s) for the copy");

        long rowTotal = 0;
        foreach (var t in tables)
        {
            try
            {
                var shape = await SchemaMirror.EnsureTargetAsync(tgt, t, cfg);
                var r = await DataCopier.CopyTableAsync(src, tgt, t, shape, cfg);
                rowTotal += r.Rows;
                Log.Info($"  {r.Table,-40} {r.Mode,-11} {r.Rows,8} row(s) {r.Ms,6} ms{(r.Note is null ? "" : $"  ({r.Note})")}");
            }
            catch (Exception ex)
            {
                errors++;
                Log.Error($"  {t.Key}: {ex.Message}");
            }
        }
        Log.Info($"data: {rowTotal} row(s) across {tables.Count - errors} table(s), {errors} failed");

        var reenabled = reverse ? 0 : await Fk.EnableAsync(tgt, cfg);
        if (reenabled > 0) Log.Info($"re-enabled {reenabled} target foreign key(s)");
    }

    if (cfg.Evidence.Enabled && !cli.DataOnly)
    {
        try
        {
            var (copied, skipped, missing) = await EvidenceSync.RunAsync(src, tgt, cfg);
            Log.Info($"evidence: {copied} copied, {skipped} already present, {missing} not yet on source");
        }
        catch (Exception ex) { errors++; Log.Error($"evidence: {ex.Message}"); }
    }

    Log.Info($"cycle done in {(Environment.TickCount64 - sw) / 1000.0:0.0}s  ({(errors == 0 ? "OK" : $"{errors} error(s)")})");
    return errors == 0 ? 0 : 1;
}

// -----------------------------------------------------------------------------------------------------

internal sealed class Cli
{
    public bool Help, Loop, DryRun, DataOnly, EvidenceOnly, NoEvidence, Push;
    public string? ConfigPath;
    public string? ModeOverride;
    public int? Interval;
    public List<string>? Tables;

    public static Cli Parse(string[] args)
    {
        var c = new Cli();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            switch (a.ToLowerInvariant())
            {
                case "run": break;
                case "push": c.Push = true; break;
                case "--mode": c.ModeOverride = Next(args, ref i); break;
                case "-h" or "--help" or "help": c.Help = true; break;
                case "--once": c.Loop = false; break;
                case "--loop": c.Loop = true; break;
                case "--dry-run": c.DryRun = true; break;
                case "--data-only": c.DataOnly = true; break;
                case "--evidence-only": c.EvidenceOnly = true; break;
                case "--no-evidence": c.NoEvidence = true; break;
                case "--config": c.ConfigPath = Next(args, ref i); break;
                case "--interval": c.Interval = int.Parse(Next(args, ref i)); break;
                case "--tables": c.Tables = Next(args, ref i).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(); break;
                default: throw new ArgumentException($"Unknown argument '{a}'. Use --help.");
            }
        }
        return c;
    }

    private static string Next(string[] args, ref int i) =>
        i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value after '{args[i]}'.");

    public static void PrintUsage() => Console.WriteLine("""
        Orient.DataSync — download OrientOne data + evidence images to the HO server.

          Orient.DataSync [run|push] [options]
            run                 normal pull Azure -> local (default). Honours Mode in the config.
            push                DR recovery: send locally-captured rows UP to Azure (insert-only, GUID-safe,
                                never overwrites Azure). Needs AzureWriteConnectionString in the config.
            --mode <m>          override the config Mode: Mirror (pull) or Standby (pull paused, PC is live)
            --config <path>     appsettings.json to use (default: next to the exe)
            --once              run a single cycle and exit (default; use this from Task Scheduler)
            --loop              run forever, sleeping IntervalSeconds between cycles
            --interval <sec>    override IntervalSeconds
            --tables A,B,C      only these tables this run
            --data-only         copy SQL data, skip images
            --evidence-only     copy images, skip SQL data
            --no-evidence       disable image copy for this run
            --dry-run           show the per-table plan (mode + watermark), copy nothing

        All connection strings, paths, schedule, Mode and per-table overrides live in appsettings.json.
        """);
}

internal static class Bootstrap
{
    public static async Task<string> EnsureTargetDatabaseAsync(string connectionString, string name)
    {
        var target = new SqlConnectionStringBuilder(connectionString);
        var master = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" };
        await using (var cn = new SqlConnection(master.ConnectionString))
        {
            await cn.OpenAsync();
            await using var cmd = new SqlCommand("""
                IF DB_ID(@name) IS NULL
                BEGIN
                    DECLARE @sql NVARCHAR(400) = N'CREATE DATABASE ' + QUOTENAME(@name) + N';';
                    EXEC (@sql);
                    SET @sql = N'ALTER DATABASE ' + QUOTENAME(@name) + N' SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;';
                    EXEC (@sql);
                    SELECT CAST(1 AS BIT);
                END
                ELSE SELECT CAST(0 AS BIT);
                """, cn) { CommandTimeout = 600 };
            cmd.Parameters.Add("@name", System.Data.SqlDbType.NVarChar, 128).Value = name;
            var created = (bool)(await cmd.ExecuteScalarAsync() ?? false);
            Log.Info(created ? $"target database {name} created (RCSI on)" : $"target database {name} already exists");
        }
        target.InitialCatalog = name;
        return target.ConnectionString;
    }
}

internal static class Fk
{
    public static async Task<int> DisableAsync(SqlConnection tgt, SyncConfig cfg)
    {
        if (!cfg.DisableTargetForeignKeys) return 0;
        return await ApplyAsync(tgt, cfg, "NOCHECK CONSTRAINT ALL");
    }

    public static async Task<int> EnableAsync(SqlConnection tgt, SyncConfig cfg)
    {
        if (!cfg.DisableTargetForeignKeys) return 0;
        try { return await ApplyAsync(tgt, cfg, "WITH CHECK CHECK CONSTRAINT ALL"); }
        catch (SqlException ex)
        {
            Log.Warn($"could not re-validate foreign keys ({ex.Message.Split('\n')[0]}); they remain disabled until the next clean cycle.");
            return 0;
        }
    }

    private static async Task<int> ApplyAsync(SqlConnection tgt, SyncConfig cfg, string clause)
    {
        await using var cmd = new SqlCommand(
            $"""
             DECLARE @sql NVARCHAR(MAX) = N'';
             SELECT @sql = @sql + N'ALTER TABLE ' + QUOTENAME(s.name) + N'.' + QUOTENAME(t.name) + N' {clause};' + CHAR(10)
             FROM sys.foreign_keys fk
             JOIN sys.tables t ON t.object_id = fk.parent_object_id
             JOIN sys.schemas s ON s.schema_id = t.schema_id;
             SELECT @sql;
             """, tgt) { CommandTimeout = cfg.CommandTimeoutSeconds };
        var sql = await cmd.ExecuteScalarAsync() as string;
        if (string.IsNullOrWhiteSpace(sql)) return 0;
        await SchemaMirror.ExecAsync(tgt, sql, cfg.CommandTimeoutSeconds);
        return sql.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
    }
}
