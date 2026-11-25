using Dapper;

namespace Orient.Admin.Data;

public sealed class EmployeeBrief
{
    public int EmployeeID { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public int? DepartmentID { get; set; }
    public string? DepartmentName { get; set; }
    public string? Designation { get; set; }
    public bool IsActive { get; set; }
}

public sealed class GpsRow
{
    public Guid GPSEventID { get; set; }
    public byte EventType { get; set; }
    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }
    public decimal? AccuracyMeters { get; set; }
    public decimal? Speed { get; set; }
    public decimal? Heading { get; set; }
    public DateTime DeviceCaptureTimeUtc { get; set; }
    public byte? BatteryLevel { get; set; }
    public bool MockLocationSignal { get; set; }
    public Guid? DutySessionID { get; set; }
}

public sealed class DutySessionRow
{
    public Guid DutySessionID { get; set; }
    public byte Status { get; set; }
    public DateTime StartDateLocal { get; set; }
    public DateTime DeviceStartTimeUtc { get; set; }
    public DateTime? DeviceEndTimeUtc { get; set; }
    public int TrackingIntervalSeconds { get; set; }
    public int PointsReceived { get; set; }
    public decimal? GpsDistanceKm { get; set; }
    public string? EndReason { get; set; }
}

/// <summary>Business events drawn on the route map (attendance, visit check-in/out, fuel).</summary>
public sealed class RouteEvent
{
    public string Kind { get; set; } = "";       // attendance-in | attendance-out | visit-in | visit-out | fuel
    public string RefType { get; set; } = "";    // Attendance | Visit | Fuel
    public Guid RefId { get; set; }
    public DateTime OccurredUtc { get; set; }
    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }
    public decimal? AccuracyMeters { get; set; }
    public string Title { get; set; } = "";
    public byte? VerificationStatus { get; set; }
}

public sealed class TrackingRepository(Db db)
{
    public async Task<EmployeeBrief?> EmployeeAsync(int employeeId, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return await cn.QuerySingleOrDefaultAsync<EmployeeBrief>(new CommandDefinition(@"
SELECT e.EmployeeID, e.EmployeeCode, e.FullName, e.DepartmentID, d.DepartmentName, e.Designation, e.IsActive
FROM dbo.AppEmployee AS e LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID WHERE e.EmployeeID = @employeeId",
            new { employeeId }, cancellationToken: ct));
    }

    /// <summary>All GPS rows (locations + diagnostics) of the window, optionally limited to one duty session. Uses IX_AppEmployeeGPSLog_EmployeeID_DeviceCaptureTimeUtc.</summary>
    public async Task<IReadOnlyList<GpsRow>> GpsAsync(int employeeId, DateTime fromUtc, DateTime toUtc, Guid? dutySessionId, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<GpsRow>(new CommandDefinition(@"
SELECT g.GPSEventID, g.EventType, g.Latitude, g.Longitude, g.AccuracyMeters, g.Speed, g.Heading, g.DeviceCaptureTimeUtc,
       g.BatteryLevel, g.MockLocationSignal, g.DutySessionID
FROM dbo.AppEmployeeGPSLog AS g
WHERE g.EmployeeID = @employeeId AND g.DeviceCaptureTimeUtc >= @fromUtc AND g.DeviceCaptureTimeUtc < @toUtc
  AND (@dutySessionId IS NULL OR g.DutySessionID = @dutySessionId)
ORDER BY g.DeviceCaptureTimeUtc", new { employeeId, fromUtc, toUtc, dutySessionId }, cancellationToken: ct, commandTimeout: 120))).ToList();
    }

    public async Task<IReadOnlyList<DutySessionRow>> DutySessionsAsync(int employeeId, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<DutySessionRow>(new CommandDefinition(@"
SELECT DutySessionID, Status, StartDateLocal, DeviceStartTimeUtc, DeviceEndTimeUtc, TrackingIntervalSeconds, PointsReceived, GpsDistanceKm, EndReason
FROM dbo.AppDutySession
WHERE EmployeeID = @employeeId AND DeviceStartTimeUtc < @toUtc AND (DeviceEndTimeUtc IS NULL OR DeviceEndTimeUtc >= @fromUtc)
ORDER BY DeviceStartTimeUtc", new { employeeId, fromUtc, toUtc }, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<RouteEvent>> EventsAsync(int employeeId, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<RouteEvent>(new CommandDefinition(@"
SELECT CASE a.AttendanceType WHEN 1 THEN 'attendance-in' ELSE 'attendance-out' END AS Kind, 'Attendance' AS RefType, a.AttendanceID AS RefId,
       a.DeviceCaptureTimeUtc AS OccurredUtc, a.Latitude, a.Longitude, a.AccuracyMeters,
       CASE a.AttendanceType WHEN 1 THEN N'Attendance check-in' ELSE N'Attendance check-out' END + ISNULL(N' · ' + rl.LocationName, N'') AS Title,
       a.VerificationStatus
FROM dbo.AppAttendance AS a LEFT JOIN dbo.AppReportingLocation AS rl ON rl.ReportingLocationID = a.ReportingLocationID
WHERE a.EmployeeID = @employeeId AND a.DeviceCaptureTimeUtc >= @fromUtc AND a.DeviceCaptureTimeUtc < @toUtc
UNION ALL
SELECT 'visit-in', 'Visit', v.VisitID, v.DeviceCheckInUtc, v.CheckInLatitude, v.CheckInLongitude, v.CheckInAccuracyMeters,
       N'Visit check-in · ' + v.PartyName, v.VerificationStatus
FROM dbo.AppVisitMaster AS v
WHERE v.EmployeeID = @employeeId AND v.DeviceCheckInUtc >= @fromUtc AND v.DeviceCheckInUtc < @toUtc
UNION ALL
SELECT 'visit-out', 'Visit', v.VisitID, v.DeviceCheckOutUtc, v.CheckOutLatitude, v.CheckOutLongitude, v.CheckOutAccuracyMeters,
       N'Visit check-out · ' + v.PartyName, v.VerificationStatus
FROM dbo.AppVisitMaster AS v
WHERE v.EmployeeID = @employeeId AND v.DeviceCheckOutUtc >= @fromUtc AND v.DeviceCheckOutUtc < @toUtc
UNION ALL
SELECT 'fuel', 'Fuel', f.FuelTransactionID, f.DeviceCaptureTimeUtc, f.Latitude, f.Longitude, f.AccuracyMeters,
       N'Fuel · ' + f.VehicleNumber + N' · ' + CONVERT(NVARCHAR(20), f.Quantity) + N' @ ₹' + CONVERT(NVARCHAR(20), f.Amount), f.VerificationStatus
FROM dbo.AppFuelTransaction AS f
WHERE f.EmployeeID = @employeeId AND f.DeviceCaptureTimeUtc >= @fromUtc AND f.DeviceCaptureTimeUtc < @toUtc
ORDER BY OccurredUtc", new { employeeId, fromUtc, toUtc }, cancellationToken: ct))).ToList();
    }
}
