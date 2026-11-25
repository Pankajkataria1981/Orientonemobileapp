using System.Data;
using Dapper;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;

namespace Orient.Admin.Data;

public sealed class SyncHealthRow
{
    public Guid DeviceID { get; set; }
    public int EmployeeID { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public int? DepartmentID { get; set; }
    public byte DeviceStatus { get; set; }
    public string? AppVersion { get; set; }
    public string? Model { get; set; }
    public DateTime? LastHeartbeatUtc { get; set; }
    public DateTime? LastSuccessfulSyncUtc { get; set; }
    public string? LastSyncError { get; set; }
    public int? LastClockSkewSeconds { get; set; }
    public int? PendingTransactions { get; set; }
    public int? PendingGpsPoints { get; set; }
    public int? PendingEvidence { get; set; }
    public long? LocalStorageBytes { get; set; }
    public int MissingEvidenceOver1h { get; set; }
    public bool? LocationPermissionGranted { get; set; }
    public bool? BackgroundLocationGranted { get; set; }
    public bool? LocationServicesEnabled { get; set; }
    public bool? BatteryOptimizationIgnored { get; set; }
    public byte? BatteryPercent { get; set; }
    public bool HasSyncProblem { get; set; }
    public int ApiErrors24h { get; set; }
    public DateTime? LastErrorUtc { get; set; }
    public string? LastErrorCode { get; set; }
}

public sealed class MissingEvidenceRow
{
    public Guid EvidenceID { get; set; }
    public int EmployeeID { get; set; }
    public string FullName { get; set; } = "";
    public string EmployeeCode { get; set; } = "";
    public byte OwnerType { get; set; }
    public Guid OwnerID { get; set; }
    public byte Kind { get; set; }
    public DateTime CapturedUtc { get; set; }
    public DateTime DeclaredUtc { get; set; }
    public int UploadAttempts { get; set; }
    public string? LastUploadError { get; set; }
    public long DeclaredSizeBytes { get; set; }
    public int Total { get; set; }
}

public sealed class SyncRepository(Db db)
{
    /// <summary>usp_Report_SyncHealth (department passed for dept scope, team/self filtered on rows).</summary>
    public async Task<IReadOnlyList<SyncHealthRow>> HealthAsync(bool onlyProblems, int? departmentId, DataScope scope, CancellationToken ct)
    {
        if (scope.Kind == "dept") departmentId = scope.DepartmentId ?? -1;
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<SyncHealthRow>(new CommandDefinition("dbo.usp_Report_SyncHealth",
            new { OnlyProblems = onlyProblems, DepartmentID = departmentId }, commandType: CommandType.StoredProcedure, cancellationToken: ct));
        return rows.Where(r => scope.Kind is "all" or "dept" || scope.Allows(r.EmployeeID, r.DepartmentID)).ToList();
    }

    public async Task<PagedList<MissingEvidenceRow>> MissingEvidenceAsync(DataScope scope, int? departmentId, ListQuery q, CancellationToken ct)
    {
        var p = scope.AddTo(new DynamicParameters());
        p.Add("dept", departmentId); p.Add("Offset", q.Offset); p.Add("PageSize", q.PageSize);
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<MissingEvidenceRow>(new CommandDefinition($@"
SELECT ev.EvidenceID, ev.EmployeeID, e.FullName, e.EmployeeCode, ev.OwnerType, ev.OwnerID, ev.Kind, ev.CapturedUtc, ev.DeclaredUtc, ev.UploadAttempts,
       ev.LastUploadError, ev.DeclaredSizeBytes, COUNT(*) OVER () AS Total
FROM dbo.AppEvidence AS ev JOIN dbo.AppEmployee AS e ON e.EmployeeID = ev.EmployeeID
WHERE ev.ReceivedUtc IS NULL AND {scope.Sql("ev.EmployeeID")} AND (@dept IS NULL OR e.DepartmentID = @dept)
ORDER BY ev.DeclaredUtc OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", p, cancellationToken: ct));
        return PagedList<MissingEvidenceRow>.From(rows, q, r => r.Total);
    }
}
