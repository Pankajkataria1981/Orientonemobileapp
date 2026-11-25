using System.Data;
using Dapper;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;

namespace Orient.Admin.Data;

public sealed class AttendanceFilter : ListQuery
{
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public int? DepartmentId { get; set; }
    public int? EmployeeId { get; set; }
    public int? LocationId { get; set; }
    public byte? Type { get; set; }
    public byte? Category { get; set; }
    public byte? Status { get; set; }
    public byte? MinRisk { get; set; }
    public bool OutsideGeofence { get; set; }
}

public sealed class AttendanceListRow
{
    public Guid AttendanceID { get; set; }
    public int EmployeeID { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public string? DepartmentName { get; set; }
    public byte AttendanceType { get; set; }
    public byte Category { get; set; }
    public string? LocationName { get; set; }
    public DateTime AttendanceDateLocal { get; set; }
    public DateTime DeviceCaptureTimeUtc { get; set; }
    public DateTime ServerReceivedUtc { get; set; }
    public bool CapturedOffline { get; set; }
    public bool? InsideGeofence { get; set; }
    public decimal? DistanceFromLocationMeters { get; set; }
    public decimal? AccuracyMeters { get; set; }
    public byte VerificationStatus { get; set; }
    public byte RiskLevel { get; set; }
    public int RiskScore { get; set; }
    public string? Flags { get; set; }
    public int EvidenceCount { get; set; }
    public int Total { get; set; }
}

public sealed class AttendanceDetail
{
    public Guid AttendanceID { get; set; }
    public int EmployeeID { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public int? DepartmentID { get; set; }
    public string? DepartmentName { get; set; }
    public Guid DeviceID { get; set; }
    public string? DeviceModel { get; set; }
    public byte AttendanceType { get; set; }
    public byte Category { get; set; }
    public int? ReportingLocationID { get; set; }
    public string? LocationName { get; set; }
    public decimal? LocationLatitude { get; set; }
    public decimal? LocationLongitude { get; set; }
    public int? LocationRadiusMeters { get; set; }
    public DateTime AttendanceDateLocal { get; set; }
    public DateTime DeviceCaptureTimeUtc { get; set; }
    public DateTime ServerReceivedUtc { get; set; }
    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }
    public decimal? AccuracyMeters { get; set; }
    public DateTime? FixTimeUtc { get; set; }
    public string? LocationProvider { get; set; }
    public bool? IsMockLocation { get; set; }
    public bool MockLocationAppDetected { get; set; }
    public bool DeveloperOptionsEnabled { get; set; }
    public bool RootIndicators { get; set; }
    public bool IsEmulator { get; set; }
    public bool AutoTimeEnabled { get; set; }
    public byte? BatteryPercent { get; set; }
    public string? NetworkType { get; set; }
    public string? Remarks { get; set; }
    public bool CapturedOffline { get; set; }
    public int? ClockSkewSeconds { get; set; }
    public decimal? DistanceFromLocationMeters { get; set; }
    public bool? InsideGeofence { get; set; }
    public byte VerificationStatus { get; set; }
    public int RiskScore { get; set; }
    public byte RiskLevel { get; set; }
    public string? Flags { get; set; }
    public string? ReviewerName { get; set; }
    public DateTime? ReviewedUtc { get; set; }
    public string? ReviewerRemarks { get; set; }
}

public sealed class VerificationResultRow
{
    public string RuleCode { get; set; } = "";
    public bool Passed { get; set; }
    public int ScoreContribution { get; set; }
    public string? Details { get; set; }
    public string Source { get; set; } = "";
    public DateTime EvaluatedUtc { get; set; }
}

public sealed class ApprovalRow
{
    public byte? FromStatus { get; set; }
    public byte ToStatus { get; set; }
    public string Remarks { get; set; } = "";
    public string DecidedBy { get; set; } = "";
    public DateTime DecidedUtc { get; set; }
}

public sealed class CorrectionRow
{
    public long AttendanceCorrectionID { get; set; }
    public Guid? AttendanceID { get; set; }
    public int EmployeeID { get; set; }
    public string? EmployeeName { get; set; }
    public DateTime CorrectionDateLocal { get; set; }
    public string CorrectionType { get; set; } = "";
    public string? FieldName { get; set; }
    public string? OldValue { get; set; }
    public string? NewValue { get; set; }
    public string Reason { get; set; } = "";
    public byte Status { get; set; }
    public string? RequestedBy { get; set; }
    public DateTime RequestedUtc { get; set; }
    public string? DecidedBy { get; set; }
    public DateTime? DecidedUtc { get; set; }
    public string? DecisionRemarks { get; set; }
}

public sealed class AttendanceRepository(Db db)
{
    private static readonly Dictionary<string, string> Sorts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["time"] = "a.DeviceCaptureTimeUtc", ["employee"] = "e.FullName", ["risk"] = "a.RiskScore", ["status"] = "a.VerificationStatus",
        ["distance"] = "a.DistanceFromLocationMeters"
    };

    public async Task<PagedList<AttendanceListRow>> ListAsync(AttendanceFilter f, DataScope scope, CancellationToken ct)
    {
        var p = scope.AddTo(new DynamicParameters(f));
        p.Add("From", f.From?.Date); p.Add("To", f.To?.Date);
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<AttendanceListRow>(new CommandDefinition($@"
SELECT a.AttendanceID, a.EmployeeID, e.EmployeeCode, e.FullName, d.DepartmentName, a.AttendanceType, a.Category, rl.LocationName,
       a.AttendanceDateLocal, a.DeviceCaptureTimeUtc, a.ServerReceivedUtc, a.CapturedOffline, a.InsideGeofence, a.DistanceFromLocationMeters,
       a.AccuracyMeters, a.VerificationStatus, a.RiskLevel, a.RiskScore, a.Flags, a.EvidenceDeclaredCount AS EvidenceCount,
       COUNT(*) OVER () AS Total
FROM dbo.AppAttendance AS a
JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.EmployeeID
LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
LEFT JOIN dbo.AppReportingLocation AS rl ON rl.ReportingLocationID = a.ReportingLocationID
WHERE {scope.Sql("a.EmployeeID")}
  AND (@From IS NULL OR a.AttendanceDateLocal >= @From) AND (@To IS NULL OR a.AttendanceDateLocal <= @To)
  AND (@DepartmentId IS NULL OR e.DepartmentID = @DepartmentId) AND (@EmployeeId IS NULL OR a.EmployeeID = @EmployeeId)
  AND (@LocationId IS NULL OR a.ReportingLocationID = @LocationId) AND (@Type IS NULL OR a.AttendanceType = @Type)
  AND (@Category IS NULL OR a.Category = @Category) AND (@Status IS NULL OR a.VerificationStatus = @Status)
  AND (@MinRisk IS NULL OR a.RiskLevel >= @MinRisk) AND (@OutsideGeofence = 0 OR a.InsideGeofence = 0)
ORDER BY {f.OrderBy(Sorts, "a.DeviceCaptureTimeUtc DESC")}
OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", p, cancellationToken: ct));
        return PagedList<AttendanceListRow>.From(rows, f, r => r.Total);
    }

    public async Task<AttendanceDetail?> GetAsync(Guid id, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return await GetAsync(cn, null, id, ct);
    }

    public static Task<AttendanceDetail?> GetAsync(IDbConnection cn, IDbTransaction? tx, Guid id, CancellationToken ct) =>
        cn.QuerySingleOrDefaultAsync<AttendanceDetail>(new CommandDefinition(@"
SELECT a.AttendanceID, a.EmployeeID, e.EmployeeCode, e.FullName, e.DepartmentID, d.DepartmentName, a.DeviceID,
       ISNULL(dev.Manufacturer + N' ', N'') + ISNULL(dev.Model, N'') AS DeviceModel,
       a.AttendanceType, a.Category, a.ReportingLocationID, rl.LocationName, rl.Latitude AS LocationLatitude, rl.Longitude AS LocationLongitude,
       rl.RadiusMeters AS LocationRadiusMeters, a.AttendanceDateLocal, a.DeviceCaptureTimeUtc, a.ServerReceivedUtc, a.Latitude, a.Longitude,
       a.AccuracyMeters, a.FixTimeUtc, a.LocationProvider, a.IsMockLocation, a.MockLocationAppDetected, a.DeveloperOptionsEnabled,
       a.RootIndicators, a.IsEmulator, a.AutoTimeEnabled, a.BatteryPercent, a.NetworkType, a.Remarks, a.CapturedOffline, a.ClockSkewSeconds,
       a.DistanceFromLocationMeters, a.InsideGeofence, a.VerificationStatus, a.RiskScore, a.RiskLevel, a.Flags,
       r.FullName AS ReviewerName, a.ReviewedUtc, a.ReviewerRemarks
FROM dbo.AppAttendance AS a
JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.EmployeeID
LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
LEFT JOIN dbo.AppReportingLocation AS rl ON rl.ReportingLocationID = a.ReportingLocationID
LEFT JOIN dbo.AppDeviceRegistration AS dev ON dev.DeviceID = a.DeviceID
LEFT JOIN dbo.AppEmployee AS r ON r.EmployeeID = a.ReviewedByEmployeeID
WHERE a.AttendanceID = @id", new { id }, tx, cancellationToken: ct));

    public async Task<IReadOnlyList<VerificationResultRow>> VerificationAsync(byte ownerType, Guid id, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<VerificationResultRow>(new CommandDefinition(@"
SELECT RuleCode, Passed, ScoreContribution, Details, Source, EvaluatedUtc FROM dbo.AppVerificationResult
WHERE OwnerType = @ownerType AND OwnerID = @id ORDER BY Passed, ScoreContribution DESC, RuleCode", new { ownerType, id }, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<ApprovalRow>> ApprovalsAsync(byte ownerType, Guid id, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<ApprovalRow>(new CommandDefinition(@"
SELECT h.FromStatus, h.ToStatus, h.Remarks, e.FullName + N' (' + e.EmployeeCode + N')' AS DecidedBy, h.DecidedUtc
FROM dbo.AppApprovalHistory AS h JOIN dbo.AppEmployee AS e ON e.EmployeeID = h.DecidedByEmployeeID
WHERE h.OwnerType = @ownerType AND h.OwnerID = @id ORDER BY h.DecidedUtc DESC", new { ownerType, id }, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<CorrectionRow>> CorrectionsAsync(Guid? attendanceId, int? status, DataScope scope, int top, CancellationToken ct)
    {
        var p = scope.AddTo(new DynamicParameters());
        p.Add("attendanceId", attendanceId); p.Add("status", status); p.Add("top", top);
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<CorrectionRow>(new CommandDefinition($@"
SELECT TOP (@top) c.AttendanceCorrectionID, c.AttendanceID, c.EmployeeID, e.FullName + N' (' + e.EmployeeCode + N')' AS EmployeeName,
       c.CorrectionDateLocal, c.CorrectionType, c.FieldName, c.OldValue, c.NewValue, c.Reason, c.Status,
       rq.FullName AS RequestedBy, c.RequestedUtc, dc.FullName AS DecidedBy, c.DecidedUtc, c.DecisionRemarks
FROM dbo.AppAttendanceCorrection AS c
JOIN dbo.AppEmployee AS e ON e.EmployeeID = c.EmployeeID
LEFT JOIN dbo.AppEmployee AS rq ON rq.EmployeeID = c.RequestedByEmployeeID
LEFT JOIN dbo.AppEmployee AS dc ON dc.EmployeeID = c.DecidedByEmployeeID
WHERE {scope.Sql("c.EmployeeID")} AND (@attendanceId IS NULL OR c.AttendanceID = @attendanceId) AND (@status IS NULL OR c.Status = @status)
ORDER BY c.RequestedUtc DESC", p, cancellationToken: ct))).ToList();
    }
}
