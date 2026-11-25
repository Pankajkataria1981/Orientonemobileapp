using System.Data;
using Dapper;
using Microsoft.Extensions.Options;
using Orient.Application.Abstractions;
using Orient.Application.Common;
using Orient.Application.Rules;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Data;
using Orient.Infrastructure.Verification;

namespace Orient.Infrastructure.Services;

/// <summary>API behaviour options (section "Api").</summary>
public sealed class ApiBehaviorOptions
{
    public const string Section = "Api";
    /// <summary>Largest accepted evidence file (PDF / voice note). Images are additionally capped by EvidenceStorage:MaxFileBytes.</summary>
    public long EvidenceMaxFileBytes { get; set; } = 20L * 1024 * 1024;
    /// <summary>Optional antivirus command line scanner (Windows Defender MpCmdRun.exe). Empty = no scan.</summary>
    public string? AvScannerPath { get; set; }
    public int AvScanTimeoutSeconds { get; set; } = 60;
    /// <summary>When the scanner fails (not "infected"), reject the upload (true) or accept with AvScanStatus=3 (false).</summary>
    public bool AvScanFailClosed { get; set; } = true;
    /// <summary>Allow anonymous APK download / latest-release lookups (AppUpdate:AllowAnonymousDownload).</summary>
    public bool AllowAnonymousAppDownload { get; set; }
}

public sealed record OwnerInfo(int EmployeeId, VerificationStatus Status, RiskLevel Risk, int RiskScore, DateTime ServerReceivedUtc, string? ReviewerRemarks, string? Flags);

/// <summary>Owner-table metadata for the polymorphic OwnerType (1 Attendance, 2 DutySession, 3 Visit, 4 Fuel).</summary>
public static class OwnerTables
{
    public static (string Table, string Id, string Received, bool HasRemarks) For(OwnerType t) => t switch
    {
        OwnerType.Attendance => ("dbo.AppAttendance", "AttendanceID", "ServerReceivedUtc", true),
        OwnerType.DutySession => ("dbo.AppDutySession", "DutySessionID", "ServerStartReceivedUtc", false),
        OwnerType.Visit => ("dbo.AppVisitMaster", "VisitID", "ServerCreatedUtc", true),
        OwnerType.Fuel => ("dbo.AppFuelTransaction", "FuelTransactionID", "ServerReceivedUtc", true),
        _ => throw new ArgumentOutOfRangeException(nameof(t))
    };

    private sealed class Row
    {
        public int EmployeeID { get; set; }
        public byte VerificationStatus { get; set; }
        public byte RiskLevel { get; set; }
        public int RiskScore { get; set; }
        public DateTime Received { get; set; }
        public string? ReviewerRemarks { get; set; }
        public string? Flags { get; set; }
    }

    public static async Task<OwnerInfo?> GetAsync(IDbConnection cn, IDbTransaction? tx, OwnerType t, Guid id, CancellationToken ct, bool lockRow = false)
    {
        var (table, idCol, received, remarks) = For(t);
        var row = await cn.QuerySingleOrDefaultAsync<Row>(new CommandDefinition($"""
            SELECT EmployeeID, VerificationStatus, RiskLevel, RiskScore, {received} AS Received, {(remarks ? "ReviewerRemarks" : "CAST(NULL AS NVARCHAR(1000))")} AS ReviewerRemarks, Flags
            FROM {table} {(lockRow ? "WITH (UPDLOCK, HOLDLOCK)" : "")} WHERE {idCol} = @id
            """, new { id }, tx, cancellationToken: ct));
        return row is null ? null : new OwnerInfo(row.EmployeeID, (VerificationStatus)row.VerificationStatus, (RiskLevel)row.RiskLevel, row.RiskScore,
            Db.Utc(row.Received), row.ReviewerRemarks, row.Flags);
    }

    /// <summary>Received → UnderVerification once no declared evidence is missing (visits only after check-out). Returns true when moved.</summary>
    public static async Task<bool> PromoteIfCompleteAsync(IDbConnection cn, IDbTransaction? tx, OwnerType t, Guid id, CancellationToken ct)
    {
        var (table, idCol, _, _) = For(t);
        var extra = t == OwnerType.Visit ? " AND o.Status = 3" : "";
        var n = await cn.ExecuteAsync(new CommandDefinition($"""
            UPDATE o SET VerificationStatus = 1, UpdatedUtc = SYSUTCDATETIME()
            FROM {table} AS o
            WHERE o.{idCol} = @id AND o.VerificationStatus = 0{extra}
              AND NOT EXISTS (SELECT 1 FROM dbo.AppEvidence AS e WHERE e.OwnerType = @ot AND e.OwnerID = @id AND e.ReceivedUtc IS NULL)
            """, new { id, ot = (byte)t }, tx, cancellationToken: ct));
        return n > 0;
    }
}

/// <summary>Helpers shared by the ingestion services (idempotency answers, blocking policies, clock skew).</summary>
public sealed class IngestionSupport(IDbConnectionFactory factory, ISettingsProvider settings, IClock clock, IOptions<ApiBehaviorOptions> api,
    IOptions<EvidenceStorageOptions> storage)
{
    public IDbConnectionFactory Factory => factory;
    public ISettingsProvider Settings => settings;
    public IClock Clock => clock;
    public long MaxEvidenceBytes => Math.Max(api.Value.EvidenceMaxFileBytes, storage.Value.MaxFileBytes);

    public static int? ClockSkewSeconds(CallerContext c, DateTime nowUtc) =>
        c.DeviceClockUtc is { } d ? (int)Math.Clamp((d - nowUtc).TotalSeconds, int.MinValue, int.MaxValue) : null;

    /// <summary>Answer for a re-sent transaction (same id): 200 AlreadyExisted with the current status; other employee ⇒ 409.</summary>
    public static async Task<SubmitResult> ExistingResultAsync(IDbConnection cn, IDbTransaction? tx, OwnerType t, Guid id, OwnerInfo owner, CallerContext caller, CancellationToken ct)
    {
        if (owner.EmployeeId != caller.EmployeeId)
            throw OrientApiException.Conflict("A record with this id already exists for another employee.");
        return new SubmitResult
        {
            Id = id, AlreadyExisted = true, Status = owner.Status, ServerReceivedUtc = owner.ServerReceivedUtc,
            MissingEvidenceIds = await EvidenceStore.MissingAsync(cn, tx, t, id, ct),
            Warnings = VerificationWriter.FlagList(owner.Flags)
        };
    }

    public async Task<SubmitResult?> TryExistingAsync(OwnerType t, Guid id, CallerContext caller, CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        var owner = await OwnerTables.GetAsync(cn, null, t, id, ct);
        return owner is null ? null : await ExistingResultAsync(cn, null, t, id, owner, caller, ct);
    }

    /// <summary>BlockMockLocation / BlockRootedDevices settings: reject (422/403) and record the security event + alert.</summary>
    public async Task EnforceBlockingAsync(CallerContext caller, GeoFix? fix, DeviceSignals? signals, string what, CancellationToken ct)
    {
        if (fix?.IsMock == true && await settings.GetBoolAsync(SettingKeys.BlockMockLocation, true, caller.EmployeeId, ct))
        {
            using var cn = await factory.OpenAsync(ct);
            await OpsWriter.SecurityEventAsync(cn, null, "MOCK_LOCATION", AlertSeverity.High, caller.EmployeeId, caller.DeviceId, caller.IpAddress, caller.CorrelationId,
                $"{what} rejected: location provider reported a mock location.", ct);
            await OpsWriter.RaiseAlertAsync(cn, null, AlertType.MockLocation, AlertSeverity.High, $"MockLocation:emp:{caller.EmployeeId}:{clock.TodayLocal():yyyyMMdd}",
                "Mock location detected", $"{what} was blocked because the phone reported a simulated (mock) location.", caller.EmployeeId, caller.DeviceId,
                caller.DepartmentId, lat: fix.Latitude, lon: fix.Longitude, ct: ct);
            throw new OrientApiException(422, ErrorCodes.MockLocationBlocked, "A simulated (mock) location was detected. Disable mock-location apps and try again.");
        }
        if (signals?.RootIndicators == true && await settings.GetBoolAsync(SettingKeys.BlockRootedDevices, false, caller.EmployeeId, ct))
        {
            using var cn = await factory.OpenAsync(ct);
            await OpsWriter.SecurityEventAsync(cn, null, "ROOTED_DEVICE_BLOCKED", AlertSeverity.High, caller.EmployeeId, caller.DeviceId, caller.IpAddress, caller.CorrelationId,
                $"{what} rejected: rooted device.", ct);
            throw new OrientApiException(403, ErrorCodes.Forbidden, "This phone shows signs of being rooted; submissions are blocked by policy.");
        }
    }

    public static IReadOnlyList<string> Warnings(IEnumerable<RuleResult> results) =>
        results.Where(r => !r.Passed).Select(r => r.RuleCode).Distinct().ToList();

    public static (int Score, RiskLevel Level) Risk(IReadOnlyList<RuleResult> results)
    {
        var score = RiskScoring.Total(results);
        return (score, RiskScoring.ToLevel(score));
    }
}
