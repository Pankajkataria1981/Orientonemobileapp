using System.Data;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Orient.Infrastructure.Core;

namespace Orient.Database;

/// <summary>
/// OrientOne database tool (OrientOneDB).
///   migrate          --connection "cs" [--create-db Name] [--compat 120] [--scripts dir] [--timeout 600] [--dry-run]
///   lint             [--path dir]
///   bootstrap-admin  --connection "cs" --code CODE --name "Full Name" [--email x] [--mobile x] [--department HO] [--mobile-user]
/// Exit codes: 0 ok, 1 failure / lint findings, 2 usage error, 3 refused.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return args.Length == 0 ? 2 : 0;
        }

        var opts = Options.Parse(args.Skip(1).ToArray());
        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "migrate" => await Migrator.RunAsync(opts),
                "lint" => Linter.Run(opts),
                "bootstrap-admin" => await BootstrapAdmin.RunAsync(opts),
                _ => Usage($"Unknown command '{args[0]}'.")
            };
        }
        catch (UsageException ex)
        {
            return Usage(ex.Message);
        }
        catch (SqlException ex)
        {
            Console.Error.WriteLine("SQL ERROR:");
            foreach (SqlError e in ex.Errors) Console.Error.WriteLine($"  Msg {e.Number}, Level {e.Class}: {e.Message}");
            return 1;
        }
    }

    internal static int Usage(string message)
    {
        Console.Error.WriteLine(message);
        PrintUsage();
        return 2;
    }

    private static void PrintUsage() => Console.WriteLine("""
        Orient.Database - SQL Server 2014 schema tool

          migrate --connection "<cs>" [--create-db <DbName>] [--compat 120] [--scripts <dir>] [--timeout <sec>] [--dry-run]
              Creates the database if missing (--create-db), sets the compatibility level, then applies Scripts/*.sql in
              name order. Applied scripts are recorded in dbo.AppSchemaVersion with a SHA-256 checksum:
                - unchanged scripts are skipped;
                - changed scripts marked '-- orient:reapply-on-change' (views/procs/seed) are re-applied;
                - scripts marked '-- orient:run-always' (permissions) run every time;
                - a changed script without a marker is an error (write a new migration instead).
              Each script runs inside one transaction (all batches or nothing).

          lint [--path <dir>]
              Scans *.sql (recursively, comments and string literals ignored) for SQL Server 2016+ / Enterprise-only syntax.
              Exit code 1 when anything is found.

          bootstrap-admin --connection "<cs>" --code <EmployeeCode> --name "<Full Name>" [--email <e>] [--mobile <m>]
                          [--department <DeptCode, default HO>] [--mobile-user]
              Creates the first SuperAdmin employee + portal credential (Argon2id, MustChangePassword = 1).
              Password from environment variable ORIENT_BOOTSTRAP_PASSWORD, otherwise prompted (no echo).
        """);
}

internal sealed class UsageException(string message) : Exception(message);

internal sealed class Options
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.OrdinalIgnoreCase);

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal)) throw new UsageException($"Unexpected argument '{a}'.");
            var key = a[2..];
            string? value = null;
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) value = args[++i];
            o._values[key] = value;
        }
        return o;
    }

    public string? Get(string key) => _values.TryGetValue(key, out var v) ? v : null;
    public bool Has(string key) => _values.ContainsKey(key);
    public string Require(string key) => Get(key) is { Length: > 0 } v ? v : throw new UsageException($"--{key} is required.");

    public int? GetInt(string key)
    {
        var v = Get(key);
        if (v is null) return null;
        return int.TryParse(v, out var n) ? n : throw new UsageException($"--{key} must be an integer.");
    }
}

// =====================================================================================================
// Script loading / splitting
// =====================================================================================================
internal sealed record SqlScript(string Name, string Path, string Text, string Checksum, bool ReapplyOnChange, bool RunAlways, bool NoTransaction)
{
    public static string DefaultDirectory => System.IO.Path.Combine(AppContext.BaseDirectory, "Scripts");

    /// <summary>Top-level Scripts/*.sql only (Scripts/manual is never applied automatically), ordinal name order.</summary>
    public static List<SqlScript> LoadAll(string directory)
    {
        if (!Directory.Exists(directory)) throw new UsageException($"Scripts directory not found: {directory}");
        return Directory.GetFiles(directory, "*.sql", SearchOption.TopDirectoryOnly)
            .OrderBy(p => System.IO.Path.GetFileName(p), StringComparer.Ordinal)
            .Select(Load)
            .ToList();
    }

    public static SqlScript Load(string path)
    {
        var text = File.ReadAllText(path, Encoding.UTF8);
        // Checksum over LF-normalised UTF-8 so git autocrlf does not cause false "changed" detections.
        var normalised = text.Replace("\r\n", "\n");
        var checksum = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalised))).ToLowerInvariant();
        var header = string.Join('\n', normalised.Split('\n').Take(5));
        return new SqlScript(System.IO.Path.GetFileName(path), path, text, checksum,
            header.Contains("orient:reapply-on-change", StringComparison.OrdinalIgnoreCase),
            header.Contains("orient:run-always", StringComparison.OrdinalIgnoreCase),
            header.Contains("orient:no-transaction", StringComparison.OrdinalIgnoreCase));
    }

    private static readonly Regex GoLine = new(@"^[ \t]*GO[ \t]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Splits on lines consisting only of GO (case-insensitive, surrounding whitespace allowed).</summary>
    public IEnumerable<(string Sql, int StartLine)> Batches()
    {
        var lines = Text.Replace("\r\n", "\n").Split('\n');
        var sb = new StringBuilder();
        var start = 1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (GoLine.IsMatch(lines[i]))
            {
                if (sb.ToString().Trim().Length > 0) yield return (sb.ToString(), start);
                sb.Clear();
                start = i + 2;
                continue;
            }
            sb.Append(lines[i]).Append('\n');
        }
        if (sb.ToString().Trim().Length > 0) yield return (sb.ToString(), start);
    }
}

// =====================================================================================================
// migrate
// =====================================================================================================
internal static class Migrator
{
    private static readonly Regex DbName = new("^[A-Za-z][A-Za-z0-9_]{0,99}$", RegexOptions.CultureInvariant);

    private const string SchemaVersionDdl = """
        IF OBJECT_ID(N'dbo.AppSchemaVersion', N'U') IS NULL
        CREATE TABLE dbo.AppSchemaVersion
        (
            SchemaVersionID INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppSchemaVersion PRIMARY KEY,
            ScriptName      NVARCHAR(260)     NOT NULL,
            Checksum        CHAR(64)          NOT NULL,
            AppliedUtc      DATETIME2(3)      NOT NULL CONSTRAINT DF_AppSchemaVersion_AppliedUtc DEFAULT (SYSUTCDATETIME()),
            AppliedBy       NVARCHAR(128)     NOT NULL CONSTRAINT DF_AppSchemaVersion_AppliedBy DEFAULT (SUSER_SNAME()),
            ApplyCount      INT               NOT NULL CONSTRAINT DF_AppSchemaVersion_ApplyCount DEFAULT (1),
            ExecutionMs     INT               NULL,
            CONSTRAINT UX_AppSchemaVersion_ScriptName UNIQUE (ScriptName)
        );
        """;

    public static async Task<int> RunAsync(Options opts)
    {
        var csb = new SqlConnectionStringBuilder(opts.Require("connection"));
        var createDb = opts.Get("create-db");
        var compat = opts.GetInt("compat");
        var timeout = opts.GetInt("timeout") ?? 600;
        var dryRun = opts.Has("dry-run");
        var scriptsDir = opts.Get("scripts") ?? SqlScript.DefaultDirectory;

        if (createDb is not null)
        {
            if (!DbName.IsMatch(createDb)) throw new UsageException("--create-db must be a simple identifier (letters, digits, underscore).");
            await EnsureDatabaseAsync(csb, createDb);
            csb.InitialCatalog = createDb;
        }
        if (string.IsNullOrEmpty(csb.InitialCatalog) || csb.InitialCatalog.Equals("master", StringComparison.OrdinalIgnoreCase))
            throw new UsageException("Specify the target database (Database=... in --connection, or --create-db).");

        var scripts = SqlScript.LoadAll(scriptsDir);
        Console.WriteLine($"Target: {csb.DataSource} / {csb.InitialCatalog}  ({scripts.Count} scripts in {scriptsDir})");

        await using var cn = new SqlConnection(csb.ConnectionString);
        await cn.OpenAsync();
        await PrintServerInfoAsync(cn);

        if (compat is not null) await SetCompatibilityAsync(cn, compat.Value);

        await ExecAsync(cn, null, SchemaVersionDdl, timeout);
        var applied = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using (var cmd = new SqlCommand("SELECT ScriptName, Checksum FROM dbo.AppSchemaVersion", cn))
        await using (var rd = await cmd.ExecuteReaderAsync())
            while (await rd.ReadAsync()) applied[rd.GetString(0)] = rd.GetString(1).Trim();

        int ran = 0, skipped = 0;
        foreach (var s in scripts)
        {
            var known = applied.TryGetValue(s.Name, out var oldSum);
            string reason;
            if (!known) reason = "new";
            else if (s.RunAlways) reason = "run-always";
            else if (string.Equals(oldSum, s.Checksum, StringComparison.OrdinalIgnoreCase)) { skipped++; Console.WriteLine($"  skip   {s.Name} (unchanged)"); continue; }
            else if (s.ReapplyOnChange) reason = "changed, re-apply";
            else
            {
                Console.Error.WriteLine($"ERROR: {s.Name} was already applied with checksum {oldSum} but the file has changed ({s.Checksum}).");
                Console.Error.WriteLine("       Table scripts must not be edited after deployment: add a new numbered migration instead.");
                return 1;
            }

            if (dryRun) { Console.WriteLine($"  would apply {s.Name} ({reason})"); continue; }

            var sw = Stopwatch.StartNew();
            Console.Write($"  apply  {s.Name} ({reason}) ... ");
            var ok = await ApplyAsync(cn, s, timeout, sw);
            if (!ok) return 1;
            Console.WriteLine($"ok ({sw.ElapsedMilliseconds} ms)");
            ran++;
        }

        Console.WriteLine(dryRun ? "Dry run finished." : $"Migration finished: {ran} applied, {skipped} unchanged.");
        return 0;
    }

    private static async Task<bool> ApplyAsync(SqlConnection cn, SqlScript s, int timeout, Stopwatch sw)
    {
        SqlTransaction? tx = s.NoTransaction ? null : (SqlTransaction)await cn.BeginTransactionAsync();
        var batchNo = 0;
        int startLine = 1;
        try
        {
            foreach (var (sql, line) in s.Batches())
            {
                batchNo++;
                startLine = line;
                await ExecAsync(cn, tx, sql, timeout);
            }

            await using (var cmd = new SqlCommand("""
                UPDATE dbo.AppSchemaVersion
                   SET Checksum = @c, AppliedUtc = SYSUTCDATETIME(), AppliedBy = SUSER_SNAME(), ApplyCount = ApplyCount + 1, ExecutionMs = @ms
                 WHERE ScriptName = @n;
                IF @@ROWCOUNT = 0
                    INSERT dbo.AppSchemaVersion (ScriptName, Checksum, ExecutionMs) VALUES (@n, @c, @ms);
                """, cn, tx))
            {
                cmd.Parameters.Add("@n", SqlDbType.NVarChar, 260).Value = s.Name;
                cmd.Parameters.Add("@c", SqlDbType.Char, 64).Value = s.Checksum;
                cmd.Parameters.Add("@ms", SqlDbType.Int).Value = (int)sw.ElapsedMilliseconds;
                await cmd.ExecuteNonQueryAsync();
            }

            if (tx is not null) await tx.CommitAsync();
            return true;
        }
        catch (SqlException ex)
        {
            Console.WriteLine("FAILED");
            Console.Error.WriteLine($"ERROR in {s.Name}, batch {batchNo} (starts at line {startLine}):");
            foreach (SqlError e in ex.Errors)
                Console.Error.WriteLine($"  Msg {e.Number}, Level {e.Class}, State {e.State}, file line ~{startLine + Math.Max(e.LineNumber, 1) - 1}: {e.Message}");
            if (tx is not null)
            {
                try { await tx.RollbackAsync(); } catch (InvalidOperationException) { /* already rolled back by XACT_ABORT */ }
                Console.Error.WriteLine("  The script was rolled back; nothing from it was applied.");
            }
            return false;
        }
        finally
        {
            if (tx is not null) await tx.DisposeAsync();
        }
    }

    internal static async Task ExecAsync(SqlConnection cn, SqlTransaction? tx, string sql, int timeout)
    {
        await using var cmd = new SqlCommand(sql, cn, tx) { CommandTimeout = timeout };
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task EnsureDatabaseAsync(SqlConnectionStringBuilder csb, string name)
    {
        var master = new SqlConnectionStringBuilder(csb.ConnectionString) { InitialCatalog = "master" };
        await using var cn = new SqlConnection(master.ConnectionString);
        await cn.OpenAsync();
        await using var cmd = new SqlCommand("""
            IF DB_ID(@name) IS NULL
            BEGIN
                DECLARE @sql NVARCHAR(400) = N'CREATE DATABASE ' + QUOTENAME(@name) + N';';
                EXEC (@sql);
                -- Readers (dashboard / live map) must not block GPS ingestion.
                SET @sql = N'ALTER DATABASE ' + QUOTENAME(@name) + N' SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;';
                EXEC (@sql);
                SELECT CAST(1 AS BIT);
            END
            ELSE SELECT CAST(0 AS BIT);
            """, cn) { CommandTimeout = 600 };
        cmd.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = name;
        var created = (bool)(await cmd.ExecuteScalarAsync() ?? false);
        Console.WriteLine(created ? $"Database {name} created (READ_COMMITTED_SNAPSHOT ON)." : $"Database {name} already exists.");
    }

    private static async Task SetCompatibilityAsync(SqlConnection cn, int level)
    {
        if (level is < 100 or > 170) throw new UsageException("--compat must be between 100 and 170 (120 = SQL Server 2014).");
        await using var get = new SqlCommand("SELECT compatibility_level FROM sys.databases WHERE name = DB_NAME()", cn);
        var current = Convert.ToInt32(await get.ExecuteScalarAsync());
        if (current != level)
        {
            await using var set = new SqlCommand($"DECLARE @sql NVARCHAR(300) = N'ALTER DATABASE ' + QUOTENAME(DB_NAME()) + N' SET COMPATIBILITY_LEVEL = {level};'; EXEC (@sql);", cn);
            await set.ExecuteNonQueryAsync();
        }
        Console.WriteLine($"Compatibility level: {level}" + (current != level ? $" (changed from {current})" : ""));
    }

    private static async Task PrintServerInfoAsync(SqlConnection cn)
    {
        await using var cmd = new SqlCommand("SELECT CAST(SERVERPROPERTY('ProductVersion') AS NVARCHAR(50)), CAST(SERVERPROPERTY('Edition') AS NVARCHAR(100))", cn);
        await using var rd = await cmd.ExecuteReaderAsync();
        if (await rd.ReadAsync())
        {
            var version = rd.GetString(0);
            Console.WriteLine($"Server: SQL Server {version} ({rd.GetString(1)})");
            if (int.TryParse(version.Split('.')[0], out var major) && major > 12)
                Console.WriteLine("NOTE: engine is newer than SQL Server 2014 (12.x); compatibility level 120 + lint is only a proxy for 2014.");
        }
    }
}

// =====================================================================================================
// lint
// =====================================================================================================
internal static class Linter
{
    private static readonly (string Name, Regex Pattern)[] Rules =
    [
        ("JSON_VALUE (2016+)", R(@"\bJSON_VALUE\b")),
        ("JSON_QUERY (2016+)", R(@"\bJSON_QUERY\b")),
        ("JSON_MODIFY (2016+)", R(@"\bJSON_MODIFY\b")),
        ("OPENJSON (2016+)", R(@"\bOPENJSON\b")),
        ("FOR JSON (2016+)", R(@"\bFOR\s+JSON\b")),
        ("ISJSON (2016+)", R(@"\bISJSON\b")),
        ("STRING_AGG (2017+)", R(@"\bSTRING_AGG\b")),
        ("STRING_SPLIT (2016+)", R(@"\bSTRING_SPLIT\b")),
        ("STRING_ESCAPE (2016+)", R(@"\bSTRING_ESCAPE\b")),
        ("CONCAT_WS (2017+)", R(@"\bCONCAT_WS\b")),
        ("TRIM( (2017+)", R(@"\bTRIM\s*\(")),
        ("TRANSLATE( (2017+)", R(@"\bTRANSLATE\s*\(")),
        ("DROP ... IF EXISTS (2016+)", R(@"\bDROP\s+\w+\s+IF\s+EXISTS\b")),
        ("CREATE OR ALTER (2016 SP1+)", R(@"\bCREATE\s+OR\s+ALTER\b")),
        ("SYSTEM_VERSIONING / temporal tables (2016+)", R(@"\bSYSTEM_VERSIONING\b")),
        ("PERIOD FOR SYSTEM_TIME (2016+)", R(@"\bPERIOD\s+FOR\s+SYSTEM_TIME\b")),
        ("APPROX_COUNT_DISTINCT (2019+)", R(@"\bAPPROX_COUNT_DISTINCT\b")),
        ("DATEDIFF_BIG (2016+)", R(@"\bDATEDIFF_BIG\b")),
        ("AT TIME ZONE (2016+)", R(@"\bAT\s+TIME\s+ZONE\b")),
        ("COMPRESS( (2016+)", R(@"\bCOMPRESS\s*\(")),
        ("DECOMPRESS( (2016+)", R(@"\bDECOMPRESS\s*\(")),
        ("SESSION_CONTEXT (2016+)", R(@"\bSESSION_CONTEXT\b")),
        ("GREATEST( (2022+)", R(@"\bGREATEST\s*\(")),
        ("LEAST( (2022+)", R(@"\bLEAST\s*\(")),
        ("DATE_BUCKET (2022+)", R(@"\bDATE_BUCKET\b")),
        ("DATETRUNC (2022+)", R(@"\bDATETRUNC\b")),
        ("GENERATE_SERIES (2022+)", R(@"\bGENERATE_SERIES\b")),
        ("DATA_COMPRESSION (Enterprise-only on 2014)", R(@"\bDATA_COMPRESSION\b")),
        ("ONLINE = ON (Enterprise-only on 2014)", R(@"\bONLINE\s*=\s*ON\b")),
        ("COLUMNSTORE (Enterprise-only on 2014)", R(@"\bCOLUMNSTORE\b")),
        ("MEMORY_OPTIMIZED (Enterprise-only on 2014)", R(@"\bMEMORY_OPTIMIZED\b")),
        ("PARTITION FUNCTION/SCHEME (Enterprise-only on 2014)", R(@"\bPARTITION\s+(FUNCTION|SCHEME)\b")),
    ];

    private static Regex R(string p) => new(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static int Run(Options opts)
    {
        var dir = opts.Get("path") ?? SqlScript.DefaultDirectory;
        if (!Directory.Exists(dir)) throw new UsageException($"Directory not found: {dir}");
        var files = Directory.GetFiles(dir, "*.sql", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToList();
        var findings = 0;
        foreach (var file in files)
        {
            var code = StripCommentsAndStrings(File.ReadAllText(file, Encoding.UTF8).Replace("\r\n", "\n"));
            var lines = code.Split('\n');
            for (var i = 0; i < lines.Length; i++)
                foreach (var (name, pattern) in Rules)
                    if (pattern.IsMatch(lines[i]))
                    {
                        findings++;
                        Console.WriteLine($"{System.IO.Path.GetRelativePath(dir, file)}({i + 1}): forbidden for SQL Server 2014 Standard: {name}");
                    }
        }
        Console.WriteLine($"lint: {files.Count} file(s) scanned, {findings} finding(s).");
        return findings == 0 ? 0 : 1;
    }

    /// <summary>Replaces comments (--, nested /* */) and string literals ('...', N'...') by spaces; keeps newlines (line numbers stay valid).
    /// Bracketed identifiers [..] are also blanked.</summary>
    internal static string StripCommentsAndStrings(string s)
    {
        var sb = new StringBuilder(s.Length);
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            var next = i + 1 < s.Length ? s[i + 1] : '\0';
            if (c == '-' && next == '-')
            {
                while (i < s.Length && s[i] != '\n') { sb.Append(' '); i++; }
            }
            else if (c == '/' && next == '*')
            {
                var depth = 0;
                while (i < s.Length)
                {
                    if (s[i] == '/' && i + 1 < s.Length && s[i + 1] == '*') { depth++; sb.Append("  "); i += 2; continue; }
                    if (s[i] == '*' && i + 1 < s.Length && s[i + 1] == '/') { depth--; sb.Append("  "); i += 2; if (depth == 0) break; continue; }
                    sb.Append(s[i] == '\n' ? '\n' : ' ');
                    i++;
                }
            }
            else if (c == '\'' || c == '[')
            {
                var close = c == '\'' ? '\'' : ']';
                sb.Append(' ');
                i++;
                while (i < s.Length)
                {
                    if (s[i] == close)
                    {
                        if (i + 1 < s.Length && s[i + 1] == close) { sb.Append("  "); i += 2; continue; } // escaped '' or ]]
                        sb.Append(' ');
                        i++;
                        break;
                    }
                    sb.Append(s[i] == '\n' ? '\n' : ' ');
                    i++;
                }
            }
            else
            {
                sb.Append(c);
                i++;
            }
        }
        return sb.ToString();
    }
}

// =====================================================================================================
// bootstrap-admin
// =====================================================================================================
internal static class BootstrapAdmin
{
    public const string PasswordEnvVar = "ORIENT_BOOTSTRAP_PASSWORD";

    public static async Task<int> RunAsync(Options opts)
    {
        var cs = opts.Require("connection");
        var code = opts.Require("code").Trim();
        var name = opts.Require("name").Trim();
        var email = opts.Get("email");
        var mobile = opts.Get("mobile");
        var deptCode = opts.Get("department") ?? "HO";
        var mobileUser = opts.Has("mobile-user");
        if (code.Length > 30 || !Regex.IsMatch(code, "^[A-Za-z0-9._-]+$")) throw new UsageException("--code: 1-30 characters (letters, digits, . _ -).");
        if (name.Length > 150) throw new UsageException("--name: at most 150 characters.");

        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync();

        // Refuse if an active SuperAdmin already exists or the code is taken.
        await using (var chk = new SqlCommand("""
            SELECT (SELECT COUNT(*) FROM dbo.AppUserRole AS ur JOIN dbo.AppRole AS r ON r.RoleID = ur.RoleID
                    JOIN dbo.AppEmployee AS e ON e.EmployeeID = ur.EmployeeID WHERE r.RoleName = N'SuperAdmin' AND e.IsActive = 1),
                   (SELECT COUNT(*) FROM dbo.AppEmployee WHERE EmployeeCode = @code),
                   (SELECT RoleID FROM dbo.AppRole WHERE RoleName = N'SuperAdmin'),
                   (SELECT DepartmentID FROM dbo.AppDepartment WHERE DepartmentCode = @dept),
                   ISNULL(TRY_CONVERT(INT, (SELECT SettingValue FROM dbo.AppSettings WHERE SettingKey = 'PasswordMinLength' AND ScopeType = 'Global')), 8)
            """, cn))
        {
            chk.Parameters.Add("@code", SqlDbType.NVarChar, 30).Value = code;
            chk.Parameters.Add("@dept", SqlDbType.NVarChar, 30).Value = deptCode;
            await using var rd = await chk.ExecuteReaderAsync();
            await rd.ReadAsync();
            var superAdmins = rd.GetInt32(0);
            var codeTaken = rd.GetInt32(1);
            if (rd.IsDBNull(2)) { Console.Error.WriteLine("Role SuperAdmin not found: run 'migrate' first."); return 1; }
            var roleId = rd.GetInt32(2);
            int? deptId = rd.IsDBNull(3) ? null : rd.GetInt32(3);
            var minLength = rd.GetInt32(4);
            await rd.CloseAsync();

            if (superAdmins > 0) { Console.Error.WriteLine("Refused: an active SuperAdmin already exists. Create further administrators in the portal."); return 3; }
            if (codeTaken > 0) { Console.Error.WriteLine($"Refused: employee code '{code}' already exists."); return 3; }
            if (deptId is null) Console.WriteLine($"Warning: department '{deptCode}' not found; the employee is created without a department.");

            var password = ReadPassword(minLength, code);
            if (password is null) return 2;

            var hash = new Argon2PasswordHasher().Hash(password);
            password = null;

            await using var tx = (SqlTransaction)await cn.BeginTransactionAsync();
            try
            {
                int employeeId;
                await using (var ins = new SqlCommand("""
                    INSERT dbo.AppEmployee (EmployeeCode, FullName, DepartmentID, Email, Mobile, IsFieldEmployee, IsActive, Designation)
                    OUTPUT inserted.EmployeeID
                    VALUES (@code, @name, @dept, @email, @mobile, 0, 1, N'System Administrator');
                    """, cn, tx))
                {
                    ins.Parameters.Add("@code", SqlDbType.NVarChar, 30).Value = code;
                    ins.Parameters.Add("@name", SqlDbType.NVarChar, 150).Value = name;
                    ins.Parameters.Add("@dept", SqlDbType.Int).Value = (object?)deptId ?? DBNull.Value;
                    ins.Parameters.Add("@email", SqlDbType.NVarChar, 256).Value = (object?)email ?? DBNull.Value;
                    ins.Parameters.Add("@mobile", SqlDbType.NVarChar, 20).Value = (object?)mobile ?? DBNull.Value;
                    employeeId = (int)(await ins.ExecuteScalarAsync())!;
                }

                await using (var cred = new SqlCommand("""
                    INSERT dbo.AppUserCredential (EmployeeID, PasswordHash, MustChangePassword, IsPortalUser, IsMobileUser)
                    VALUES (@id, @hash, 1, 1, @mobileUser);
                    INSERT dbo.AppPasswordHistory (EmployeeID, PasswordHash, ChangeReason) VALUES (@id, @hash, 'Bootstrap');
                    INSERT dbo.AppUserRole (EmployeeID, RoleID) VALUES (@id, @role);
                    """, cn, tx))
                {
                    cred.Parameters.Add("@id", SqlDbType.Int).Value = employeeId;
                    cred.Parameters.Add("@hash", SqlDbType.VarChar, 256).Value = hash;
                    cred.Parameters.Add("@mobileUser", SqlDbType.Bit).Value = mobileUser;
                    cred.Parameters.Add("@role", SqlDbType.Int).Value = roleId;
                    await cred.ExecuteNonQueryAsync();
                }

                await using (var audit = new SqlCommand("dbo.usp_AppAuditLog_Insert", cn, tx) { CommandType = CommandType.StoredProcedure })
                {
                    audit.Parameters.Add("@ActorEmployeeId", SqlDbType.Int).Value = DBNull.Value;
                    audit.Parameters.Add("@ActorType", SqlDbType.VarChar, 20).Value = "System";
                    audit.Parameters.Add("@Action", SqlDbType.VarChar, 100).Value = "BootstrapAdmin";
                    audit.Parameters.Add("@EntityType", SqlDbType.VarChar, 100).Value = "AppEmployee";
                    audit.Parameters.Add("@EntityId", SqlDbType.NVarChar, 100).Value = employeeId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    audit.Parameters.Add("@NewValues", SqlDbType.NVarChar, -1).Value =
                        $"{{\"EmployeeCode\":\"{code}\",\"Role\":\"SuperAdmin\",\"MustChangePassword\":true,\"Source\":\"Orient.Database bootstrap-admin\",\"MachineName\":\"{Environment.MachineName}\"}}";
                    await audit.ExecuteNonQueryAsync();
                }

                await tx.CommitAsync();
                Console.WriteLine($"SuperAdmin '{code}' created (EmployeeID {employeeId}). The password must be changed at first login.");
                if (Environment.GetEnvironmentVariable(PasswordEnvVar) is not null)
                    Console.WriteLine($"Remove the {PasswordEnvVar} environment variable now.");
                return 0;
            }
            catch
            {
                await tx.RollbackAsync();
                throw;
            }
        }
    }

    private static string? ReadPassword(int minLength, string code)
    {
        var pwd = Environment.GetEnvironmentVariable(PasswordEnvVar);
        if (pwd is null)
        {
            if (Console.IsInputRedirected)
            {
                Console.Error.WriteLine($"No console available: set {PasswordEnvVar}.");
                return null;
            }
            pwd = Prompt("Password: ");
            var again = Prompt("Confirm password: ");
            if (pwd != again) { Console.Error.WriteLine("Passwords do not match."); return null; }
        }

        if (pwd.Length < minLength) { Console.Error.WriteLine($"Password must be at least {minLength} characters."); return null; }
        if (!pwd.Any(char.IsLetter) || !pwd.Any(char.IsDigit)) { Console.Error.WriteLine("Password must contain letters and digits."); return null; }
        if (pwd.Contains(code, StringComparison.OrdinalIgnoreCase)) { Console.Error.WriteLine("Password must not contain the employee code."); return null; }
        return pwd;
    }

    private static string Prompt(string label)
    {
        Console.Write(label);
        var sb = new StringBuilder();
        while (true)
        {
            var k = Console.ReadKey(intercept: true);
            if (k.Key == ConsoleKey.Enter) break;
            if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
            if (!char.IsControl(k.KeyChar)) sb.Append(k.KeyChar);
        }
        Console.WriteLine();
        return sb.ToString();
    }
}
