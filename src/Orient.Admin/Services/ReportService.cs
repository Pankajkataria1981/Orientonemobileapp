using System.Data;
using Dapper;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;

namespace Orient.Admin.Services;

public sealed class ReportParams
{
    public DateTime? Date { get; set; }
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public int? DepartmentId { get; set; }
    public int? EmployeeId { get; set; }
    public int? VehicleId { get; set; }

    public string Describe() => string.Join("; ", new[]
    {
        Date is null ? null : $"date={Date:yyyy-MM-dd}", From is null ? null : $"from={From:yyyy-MM-dd}", To is null ? null : $"to={To:yyyy-MM-dd}",
        DepartmentId is null ? null : $"dept={DepartmentId}", EmployeeId is null ? null : $"employee={EmployeeId}", VehicleId is null ? null : $"vehicle={VehicleId}"
    }.Where(s => s is not null));
}

[Flags]
public enum ReportInputs { None = 0, Date = 1, Range = 2, Department = 4, Employee = 8, EmployeeRequired = 16, Vehicle = 32, VehicleRequired = 64 }

public sealed record ReportDefinition(string Key, string Category, string Title, string Description, ReportInputs Inputs, string Source);

/// <summary>
/// Report catalogue: every usp_Report_* procedure plus attendance / tracking / visit / fuel / management reports written as
/// parameterised SQL Server 2014 queries. Every report is restricted to the viewer's data scope. UTC columns are shown in local time.
/// </summary>
public sealed class ReportService(Db db, PortalTime time, RouteService routes)
{
    private const ReportInputs RangeDept = ReportInputs.Range | ReportInputs.Department;

    public static readonly IReadOnlyList<ReportDefinition> Catalogue = new[]
    {
        new ReportDefinition("attendance-daily", "Attendance", "Daily attendance", "One row per employee: present / checked-in only / absent, first check-in, geofence, worked minutes.", ReportInputs.Date | ReportInputs.Department, "usp_Report_DailyAttendance"),
        new ReportDefinition("attendance-employee", "Attendance", "Employee-wise attendance", "Days present, check-ins/outs, outside geofence, offline captures, flagged and rejected per employee.", RangeDept | ReportInputs.Employee, "query"),
        new ReportDefinition("attendance-location", "Attendance", "Location-wise attendance", "Check-ins per reporting location with geofence results.", RangeDept, "query"),
        new ReportDefinition("attendance-missing", "Attendance", "Missing attendance", "Active employees without a check-in; shows whether the phone still holds unsynchronised data.", ReportInputs.Date | ReportInputs.Department, "usp_Report_MissingAttendance"),
        new ReportDefinition("attendance-suspicious", "Attendance", "Flagged / high-risk attendance", "Attendance flagged for review or with high risk (flags are not proof of misconduct).", RangeDept | ReportInputs.Employee, "query"),

        new ReportDefinition("tracking-last-location", "Tracking", "Last known location", "Latest GPS fix per employee with age; old fixes are not current positions.", ReportInputs.Department, "vw_AppLiveLocation"),
        new ReportDefinition("tracking-stoppage", "Tracking", "Stoppage report", "Stops (≥ 10 min within 100 m) detected by the shared RouteAnalyzer for one employee and day.", ReportInputs.Date | ReportInputs.EmployeeRequired, "RouteAnalyzer"),
        new ReportDefinition("tracking-gps-gaps", "Tracking", "GPS gaps", "Intervals without a location fix longer than interval × GpsGapFactor, with the diagnostic reason when recorded.", ReportInputs.Range | ReportInputs.EmployeeRequired, "usp_Report_GpsGaps"),

        new ReportDefinition("visit-employee", "Visits", "Employee-wise visits", "Planned vs actual visits per employee, durations, outcomes, follow-ups.", RangeDept | ReportInputs.Employee, "usp_Report_VisitSummary"),
        new ReportDefinition("visit-party", "Visits", "Party-wise visits", "Visits per party / customer.", RangeDept, "query"),
        new ReportDefinition("visit-purpose", "Visits", "Purpose-wise visits", "Visits per purpose and type.", RangeDept, "query"),
        new ReportDefinition("visit-planned-completed", "Visits", "Planned vs completed (daily)", "Planned assignments, completed, pending, missed and unplanned visits per day.", RangeDept, "query"),
        new ReportDefinition("visit-duration", "Visits", "Visit duration", "Completed visits with check-in / check-out and duration.", RangeDept | ReportInputs.Employee, "query"),
        new ReportDefinition("visit-outcome", "Visits", "Visit outcome", "Visits grouped by outcome.", RangeDept, "query"),
        new ReportDefinition("visit-followups", "Visits", "Pending follow-ups", "Open follow-up tasks from visits.", ReportInputs.Department | ReportInputs.Employee, "query"),

        new ReportDefinition("fuel-vehicle", "Fuel", "Vehicle-wise fuel cost", "Totals, odometer distance and efficiency per vehicle.", RangeDept | ReportInputs.Vehicle, "usp_Report_FuelByVehicle"),
        new ReportDefinition("fuel-employee", "Fuel", "Employee-wise fuel transactions", "Transactions, quantity and amount per employee.", RangeDept | ReportInputs.Employee, "query"),
        new ReportDefinition("fuel-type", "Fuel", "Fuel quantity by fuel type", "Quantity, amount and average rate per fuel type.", RangeDept, "query"),
        new ReportDefinition("fuel-odometer", "Fuel", "Odometer history", "Odometer readings of a vehicle with distance since last fill and efficiency.", ReportInputs.Range | ReportInputs.VehicleRequired, "query"),
        new ReportDefinition("fuel-anomalies", "Fuel", "Consumption anomalies", "Fuel rule alerts (efficiency, quantity vs tank, odometer, distance, rate × quantity). For review only.", RangeDept, "query"),
        new ReportDefinition("fuel-duplicate-receipts", "Fuel", "Duplicate receipts", "Bill numbers used on more than one fuel transaction.", RangeDept, "query"),
        new ReportDefinition("fuel-pending", "Fuel", "Pending fuel verification", "Fuel transactions received, under verification or flagged.", RangeDept, "query"),

        new ReportDefinition("mgmt-daily-activity", "Management", "Consolidated daily activity", "Per employee and day: duty, attendance, visits, fuel, GPS points and GPS-estimated km.", RangeDept | ReportInputs.Employee, "query"),
        new ReportDefinition("mgmt-department", "Management", "Department performance indicators", "Per department: employees, attendance days, visits, fuel cost, flagged items, open alerts.", ReportInputs.Range, "query"),
        new ReportDefinition("mgmt-expense", "Management", "Field expense summary (fuel)", "Fuel expense per department and employee.", RangeDept, "query"),
        new ReportDefinition("mgmt-exceptions", "Management", "Exception report", "Operational alerts raised in the period.", RangeDept, "query"),
        new ReportDefinition("mgmt-sync-health", "Management", "Sync health", "Device synchronisation health incl. API errors in the last 24 h.", ReportInputs.Department, "usp_Report_SyncHealth"),
    };

    public static ReportDefinition? Find(string? key) => Catalogue.FirstOrDefault(r => r.Key == key);

    public async Task<ReportTable> RunAsync(ReportDefinition def, ReportParams p, DataScope scope, CancellationToken ct)
    {
        var today = time.Today;
        p.Date ??= today;
        p.From ??= today.AddDays(-6);
        p.To ??= today;
        if (p.To < p.From) (p.From, p.To) = (p.To, p.From);
        if ((p.To!.Value - p.From!.Value).TotalDays > 366) throw new ReviewException("The period is limited to 366 days.");
        if (def.Inputs.HasFlag(ReportInputs.EmployeeRequired) && p.EmployeeId is null) throw new ReviewException("Select an employee.");
        if (def.Inputs.HasFlag(ReportInputs.VehicleRequired) && p.VehicleId is null) throw new ReviewException("Select a vehicle.");
        var dept = scope.Kind == "dept" ? scope.DepartmentId ?? -1 : p.DepartmentId;

        var t = new ReportTable { Title = def.Title, Subtitle = Period(def, p) };
        var dp = scope.AddTo(new DynamicParameters());
        dp.Add("Date", p.Date.Value.Date); dp.Add("From", p.From.Value.Date); dp.Add("To", p.To.Value.Date);
        dp.Add("Dept", dept); dp.Add("Emp", p.EmployeeId); dp.Add("Veh", p.VehicleId);
        var s = (Func<string, string>)scope.Sql;

        switch (def.Key)
        {
            case "attendance-daily":
                await ProcAsync(t, "dbo.usp_Report_DailyAttendance", new { DateLocal = p.Date.Value.Date, DepartmentID = dept }, scope, ct,
                    "EmployeeCode|Code", "FullName|Name", "DepartmentName|Department", "AttendanceStatus|Status", "FirstCheckInUtc|First check-in", "CheckInLocationName|Location",
                    "CheckInInsideGeofence|Inside geofence", "CheckInDistanceMeters|Distance m|N0", "LastCheckOutUtc|Last check-out", "WorkedMinutes|Worked min",
                    "CheckInCount|Check-ins", "CheckOutCount|Check-outs", "FlaggedCount|Flagged", "PendingVerificationCount|Pending", "CapturedOfflineCount|Offline", "MaxRiskLevel|Max risk");
                break;
            case "attendance-employee":
                await QueryAsync(t, $@"
SELECT e.EmployeeCode, e.FullName, d.DepartmentName, COUNT(DISTINCT CASE WHEN a.AttendanceType = 1 THEN a.AttendanceDateLocal END) AS DaysPresent,
       SUM(CASE WHEN a.AttendanceType = 1 THEN 1 ELSE 0 END) AS CheckIns, SUM(CASE WHEN a.AttendanceType = 2 THEN 1 ELSE 0 END) AS CheckOuts,
       SUM(CASE WHEN a.InsideGeofence = 0 THEN 1 ELSE 0 END) AS OutsideGeofence, SUM(CASE WHEN a.CapturedOffline = 1 THEN 1 ELSE 0 END) AS Offline,
       SUM(CASE WHEN a.VerificationStatus = 3 THEN 1 ELSE 0 END) AS Flagged, SUM(CASE WHEN a.VerificationStatus = 4 THEN 1 ELSE 0 END) AS Rejected,
       CAST(AVG(CAST(a.RiskScore AS DECIMAL(9,2))) AS DECIMAL(9,1)) AS AvgRisk
FROM dbo.AppAttendance AS a JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.EmployeeID LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
WHERE a.AttendanceDateLocal BETWEEN @From AND @To AND {s("a.EmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept) AND (@Emp IS NULL OR a.EmployeeID = @Emp)
GROUP BY e.EmployeeCode, e.FullName, d.DepartmentName ORDER BY d.DepartmentName, e.FullName", dp, ct,
                    "EmployeeCode|Code", "FullName|Name", "DepartmentName|Department", "DaysPresent|Days present", "CheckIns|Check-ins", "CheckOuts|Check-outs",
                    "OutsideGeofence|Outside geofence", "Offline|Captured offline", "Flagged|Flagged", "Rejected|Rejected", "AvgRisk|Avg risk score");
                break;
            case "attendance-location":
                await QueryAsync(t, $@"
SELECT ISNULL(rl.LocationCode, N'—') AS LocationCode, ISNULL(rl.LocationName, N'(no reporting location / field)') AS LocationName, COUNT(*) AS CheckIns,
       COUNT(DISTINCT a.EmployeeID) AS Employees, SUM(CASE WHEN a.InsideGeofence = 1 THEN 1 ELSE 0 END) AS Inside, SUM(CASE WHEN a.InsideGeofence = 0 THEN 1 ELSE 0 END) AS Outside,
       CAST(AVG(a.DistanceFromLocationMeters) AS DECIMAL(10,1)) AS AvgDistance, SUM(CASE WHEN a.VerificationStatus = 3 THEN 1 ELSE 0 END) AS Flagged
FROM dbo.AppAttendance AS a JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.EmployeeID LEFT JOIN dbo.AppReportingLocation AS rl ON rl.ReportingLocationID = a.ReportingLocationID
WHERE a.AttendanceType = 1 AND a.AttendanceDateLocal BETWEEN @From AND @To AND {s("a.EmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept)
GROUP BY rl.LocationCode, rl.LocationName ORDER BY CheckIns DESC", dp, ct,
                    "LocationCode|Code", "LocationName|Location", "CheckIns|Check-ins", "Employees|Employees", "Inside|Inside geofence", "Outside|Outside geofence", "AvgDistance|Avg distance m", "Flagged|Flagged");
                break;
            case "attendance-missing":
                await ProcAsync(t, "dbo.usp_Report_MissingAttendance", new { DateLocal = p.Date.Value.Date, DepartmentID = dept }, scope, ct,
                    "EmployeeCode|Code", "FullName|Name", "DepartmentName|Department", "Designation|Designation", "Mobile|Mobile", "ManagerName|Manager",
                    "IsFieldEmployee|Field", "StartedDutyToday|Started duty", "HasPendingDeviceData|Data pending on phone", "PendingTransactions|Pending tx",
                    "LastHeartbeatUtc|Last heartbeat", "LastFixUtc|Last GPS fix");
                t.Notes.Add("Employees with data pending on the phone may have checked in offline; do not treat them as absent until the phone synchronises.");
                break;
            case "attendance-suspicious":
                await QueryAsync(t, $@"
SELECT a.DeviceCaptureTimeUtc, e.EmployeeCode, e.FullName, d.DepartmentName, CASE a.AttendanceType WHEN 1 THEN 'Check-in' ELSE 'Check-out' END AS AttType,
       rl.LocationName, a.DistanceFromLocationMeters, a.AccuracyMeters, a.IsMockLocation, a.RiskScore, a.RiskLevel, a.Flags,
       CASE a.VerificationStatus WHEN 0 THEN 'Received' WHEN 1 THEN 'Under verification' WHEN 2 THEN 'Verified' WHEN 3 THEN 'Flagged' WHEN 4 THEN 'Rejected' END AS Verification
FROM dbo.AppAttendance AS a JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.EmployeeID LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
LEFT JOIN dbo.AppReportingLocation AS rl ON rl.ReportingLocationID = a.ReportingLocationID
WHERE a.AttendanceDateLocal BETWEEN @From AND @To AND (a.VerificationStatus = 3 OR a.RiskLevel >= 3) AND {s("a.EmployeeID")}
  AND (@Dept IS NULL OR e.DepartmentID = @Dept) AND (@Emp IS NULL OR a.EmployeeID = @Emp)
ORDER BY a.DeviceCaptureTimeUtc DESC", dp, ct,
                    "DeviceCaptureTimeUtc|Time", "EmployeeCode|Code", "FullName|Name", "DepartmentName|Department", "AttType|Type", "LocationName|Location",
                    "DistanceFromLocationMeters|Distance m|N0", "AccuracyMeters|Accuracy m|N0", "IsMockLocation|Mock fix", "RiskScore|Risk score", "RiskLevel|Risk level", "Flags|Flags", "Verification|Verification");
                t.Notes.Add("Flags are indicators for review, not proof of misconduct.");
                break;
            case "tracking-last-location":
                await QueryAsync(t, $@"
SELECT l.EmployeeCode, l.FullName, l.DepartmentName, l.OnDuty, l.Latitude, l.Longitude, l.AccuracyMeters, l.LastFixUtc,
       CAST(l.AgeSeconds / 60.0 AS DECIMAL(12,1)) AS AgeMinutes, l.BatteryLevel, l.LastServerContactUtc, l.MockLocationSignal
FROM dbo.vw_AppLiveLocation AS l WHERE {s("l.EmployeeID")} AND (@Dept IS NULL OR l.DepartmentID = @Dept)
ORDER BY l.DepartmentName, l.FullName", dp, ct,
                    "EmployeeCode|Code", "FullName|Name", "DepartmentName|Department", "OnDuty|On duty", "Latitude|Latitude", "Longitude|Longitude", "AccuracyMeters|Accuracy m|N0",
                    "LastFixUtc|Last fix", "AgeMinutes|Age (min)", "BatteryLevel|Battery %", "LastServerContactUtc|Last contact", "MockLocationSignal|Mock signal");
                t.Notes.Add("These are the last recorded positions, not necessarily current ones — check the age column.");
                break;
            case "tracking-stoppage":
            {
                var (fromUtc, toUtc) = time.DayRangeUtc(p.Date.Value, p.Date.Value);
                var r = await routes.BuildAsync(p.EmployeeId!.Value, fromUtc, toUtc, null, ct);
                t.Col("from", "From").Col("to", "To").Col("minutes", "Minutes", numeric: true).Col("lat", "Latitude", numeric: true).Col("lon", "Longitude", numeric: true);
                foreach (var st in r.Route.Stops) t.Rows.Add(new object?[] { time.ToLocal(st.FromUtc), time.ToLocal(st.ToUtc), st.Minutes, Math.Round(st.Latitude, 6), Math.Round(st.Longitude, 6) });
                t.Notes.Add($"GPS-estimated distance (not odometer): {r.Route.GpsDistanceKm:0.00} km; points: {r.Route.Points.Count}; gaps: {r.Route.Gaps.Count}.");
                break;
            }
            case "tracking-gps-gaps":
            {
                var (fromUtc, toUtc) = time.DayRangeUtc(p.From.Value, p.To.Value);
                if (toUtc > DateTime.UtcNow) toUtc = DateTime.UtcNow;
                await ProcAsync(t, "dbo.usp_Report_GpsGaps", new { EmployeeID = p.EmployeeId, FromUtc = fromUtc, ToUtc = toUtc }, null, ct,
                    "FromUtc|From", "ToUtc|To", "GapMinutes|Gap (min)", "Reason|Reason (diagnostic)", "FromLatitude|From lat", "FromLongitude|From lon", "ToLatitude|To lat", "ToLongitude|To lon", "ThresholdSeconds|Threshold s");
                break;
            }
            case "visit-employee":
                await ProcAsync(t, "dbo.usp_Report_VisitSummary", new { FromLocal = p.From.Value.Date, ToLocal = p.To.Value.Date, EmployeeID = p.EmployeeId, DepartmentID = dept }, scope, ct,
                    "EmployeeCode|Code", "FullName|Name", "DepartmentName|Department", "PlannedAssignments|Planned", "AssignmentsCompleted|Planned completed",
                    "AssignmentsPending|Pending", "AssignmentsMissed|Missed", "TotalVisits|Visits", "Completed|Completed", "InProgress|In progress", "UnplannedVisits|Unplanned",
                    "AvgDurationMinutes|Avg min", "TotalDurationMinutes|Total min", "SuccessfulOutcomes|Successful", "FollowUpsRequired|Follow-ups", "FlaggedVisits|Flagged");
                break;
            case "visit-party":
                await QueryAsync(t, $@"
SELECT v.PartyName, MAX(pm.City) AS City, COUNT(*) AS Visits, COUNT(DISTINCT v.EmployeeID) AS Employees, SUM(CASE WHEN v.Status = 3 THEN 1 ELSE 0 END) AS Completed,
       CAST(AVG(CAST(v.DurationMinutes AS DECIMAL(9,1))) AS DECIMAL(9,1)) AS AvgMinutes, SUM(CASE WHEN v.Outcome = 1 THEN 1 ELSE 0 END) AS Successful, MAX(v.VisitDateLocal) AS LastVisit
FROM dbo.AppVisitMaster AS v JOIN dbo.AppEmployee AS e ON e.EmployeeID = v.EmployeeID LEFT JOIN dbo.AppPartyMaster AS pm ON pm.PartyID = v.PartyID
WHERE v.VisitDateLocal BETWEEN @From AND @To AND {s("v.EmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept)
GROUP BY v.PartyName ORDER BY Visits DESC", dp, ct,
                    "PartyName|Party", "City|City", "Visits|Visits", "Employees|Employees", "Completed|Completed", "AvgMinutes|Avg min", "Successful|Successful outcome", "LastVisit|Last visit");
                break;
            case "visit-purpose":
                await QueryAsync(t, $@"
SELECT ISNULL(vt.VisitTypeName, N'—') AS VisitType, ISNULL(vp.PurposeName, N'—') AS Purpose, COUNT(*) AS Visits, SUM(CASE WHEN v.Status = 3 THEN 1 ELSE 0 END) AS Completed,
       CAST(AVG(CAST(v.DurationMinutes AS DECIMAL(9,1))) AS DECIMAL(9,1)) AS AvgMinutes, SUM(CASE WHEN v.FollowUpRequired = 1 THEN 1 ELSE 0 END) AS FollowUps
FROM dbo.AppVisitMaster AS v JOIN dbo.AppEmployee AS e ON e.EmployeeID = v.EmployeeID
LEFT JOIN dbo.AppVisitTypeMaster AS vt ON vt.VisitTypeID = v.VisitTypeID LEFT JOIN dbo.AppVisitPurposeMaster AS vp ON vp.VisitPurposeID = v.VisitPurposeID
WHERE v.VisitDateLocal BETWEEN @From AND @To AND {s("v.EmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept)
GROUP BY vt.VisitTypeName, vp.PurposeName ORDER BY Visits DESC", dp, ct,
                    "VisitType|Visit type", "Purpose|Purpose", "Visits|Visits", "Completed|Completed", "AvgMinutes|Avg min", "FollowUps|Follow-ups");
                break;
            case "visit-planned-completed":
                await QueryAsync(t, $@"
;WITH d AS (SELECT @From AS Day UNION ALL SELECT DATEADD(DAY, 1, Day) FROM d WHERE Day < @To)
SELECT d.Day,
  (SELECT COUNT(*) FROM dbo.AppVisitAssignment AS a JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.AssignedEmployeeID WHERE a.PlannedDateLocal = d.Day AND {s("a.AssignedEmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept)) AS Planned,
  (SELECT COUNT(*) FROM dbo.AppVisitAssignment AS a JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.AssignedEmployeeID WHERE a.PlannedDateLocal = d.Day AND a.Status = 3 AND {s("a.AssignedEmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept)) AS PlannedCompleted,
  (SELECT COUNT(*) FROM dbo.AppVisitAssignment AS a JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.AssignedEmployeeID WHERE a.PlannedDateLocal = d.Day AND a.Status = 1 AND {s("a.AssignedEmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept)) AS Pending,
  (SELECT COUNT(*) FROM dbo.AppVisitAssignment AS a JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.AssignedEmployeeID WHERE a.PlannedDateLocal = d.Day AND a.Status = 6 AND {s("a.AssignedEmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept)) AS Missed,
  (SELECT COUNT(*) FROM dbo.AppVisitMaster AS v JOIN dbo.AppEmployee AS e ON e.EmployeeID = v.EmployeeID WHERE v.VisitDateLocal = d.Day AND v.AssignmentID IS NULL AND {s("v.EmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept)) AS Unplanned,
  (SELECT COUNT(*) FROM dbo.AppVisitMaster AS v JOIN dbo.AppEmployee AS e ON e.EmployeeID = v.EmployeeID WHERE v.VisitDateLocal = d.Day AND v.Status = 3 AND {s("v.EmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept)) AS VisitsCompleted
FROM d ORDER BY d.Day OPTION (MAXRECURSION 400)", dp, ct,
                    "Day|Date", "Planned|Planned", "PlannedCompleted|Planned completed", "Pending|Pending", "Missed|Missed", "Unplanned|Unplanned visits", "VisitsCompleted|All completed visits");
                break;
            case "visit-duration":
                await QueryAsync(t, $@"
SELECT v.VisitDateLocal, e.EmployeeCode, e.FullName, v.PartyName, v.DeviceCheckInUtc, v.DeviceCheckOutUtc, v.DurationMinutes, v.CheckInDistanceFromPlannedMeters
FROM dbo.AppVisitMaster AS v JOIN dbo.AppEmployee AS e ON e.EmployeeID = v.EmployeeID
WHERE v.Status = 3 AND v.VisitDateLocal BETWEEN @From AND @To AND {s("v.EmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept) AND (@Emp IS NULL OR v.EmployeeID = @Emp)
ORDER BY v.DurationMinutes DESC", dp, ct,
                    "VisitDateLocal|Date", "EmployeeCode|Code", "FullName|Name", "PartyName|Party", "DeviceCheckInUtc|Check-in", "DeviceCheckOutUtc|Check-out",
                    "DurationMinutes|Duration min", "CheckInDistanceFromPlannedMeters|Distance from plan m|N0");
                break;
            case "visit-outcome":
                await QueryAsync(t, $@"
SELECT CASE v.Outcome WHEN 1 THEN 'Successful' WHEN 2 THEN 'Partially completed' WHEN 3 THEN 'Not completed' WHEN 4 THEN 'Party not available'
                      WHEN 5 THEN 'Rescheduled' WHEN 9 THEN 'Other' ELSE '(not checked out)' END AS Outcome, COUNT(*) AS Visits, COUNT(DISTINCT v.EmployeeID) AS Employees,
       SUM(CASE WHEN v.FollowUpRequired = 1 THEN 1 ELSE 0 END) AS FollowUps
FROM dbo.AppVisitMaster AS v JOIN dbo.AppEmployee AS e ON e.EmployeeID = v.EmployeeID
WHERE v.VisitDateLocal BETWEEN @From AND @To AND {s("v.EmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept)
GROUP BY v.Outcome ORDER BY Visits DESC", dp, ct, "Outcome|Outcome", "Visits|Visits", "Employees|Employees", "FollowUps|Follow-ups");
                break;
            case "visit-followups":
                await QueryAsync(t, $@"
SELECT f.FollowUpDateUtc, e.EmployeeCode, e.FullName, v.PartyName, v.VisitDateLocal, f.NextAction, f.CreatedUtc
FROM dbo.AppVisitFollowUp AS f JOIN dbo.AppVisitMaster AS v ON v.VisitID = f.VisitID JOIN dbo.AppEmployee AS e ON e.EmployeeID = f.AssignedToEmployeeID
WHERE f.Status = 1 AND {s("f.AssignedToEmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept) AND (@Emp IS NULL OR f.AssignedToEmployeeID = @Emp)
ORDER BY f.FollowUpDateUtc", dp, ct,
                    "FollowUpDateUtc|Follow-up due", "EmployeeCode|Code", "FullName|Assigned to", "PartyName|Party", "VisitDateLocal|Visit date", "NextAction|Next action", "CreatedUtc|Created");
                break;
            case "fuel-vehicle":
                if (scope.Kind is "all" or "dept")
                    await ProcAsync(t, "dbo.usp_Report_FuelByVehicle", new { FromLocal = p.From.Value.Date, ToLocal = p.To.Value.Date, VehicleID = p.VehicleId, DepartmentID = dept }, null, ct,
                        "RegistrationNumber|Vehicle", "MakeModel|Make / model", "Transactions|Transactions", "Employees|Employees", "TotalQuantity|Quantity|0.00",
                        "TotalAmount|Amount ₹|N2", "AvgRate|Avg rate|0.00", "OdometerDistanceKm|Odometer km", "ComputedEfficiencyKmPerUnit|km/unit (odometer)",
                        "ExpectedEfficiency|Expected km/unit", "FlaggedCount|Flagged", "PendingCount|Pending", "RejectedCount|Rejected", "MaxRiskLevel|Max risk");
                else
                    await QueryAsync(t, $@"
SELECT f.VehicleNumber, COUNT(*) AS Transactions, SUM(f.Quantity) AS TotalQuantity, SUM(f.Amount) AS TotalAmount, MAX(f.OdometerKm) - MIN(f.OdometerKm) AS OdometerDistanceKm,
       SUM(CASE WHEN f.VerificationStatus = 3 THEN 1 ELSE 0 END) AS FlaggedCount
FROM dbo.AppFuelTransaction AS f WHERE f.TransactionDateLocal BETWEEN @From AND @To AND f.VerificationStatus <> 4 AND {s("f.EmployeeID")} AND (@Veh IS NULL OR f.VehicleID = @Veh)
GROUP BY f.VehicleNumber ORDER BY TotalAmount DESC", dp, ct,
                        "VehicleNumber|Vehicle", "Transactions|Transactions", "TotalQuantity|Quantity|0.00", "TotalAmount|Amount ₹|N2", "OdometerDistanceKm|Odometer km", "FlaggedCount|Flagged");
                t.Notes.Add("Rejected transactions are excluded from totals.");
                break;
            case "fuel-employee":
                await QueryAsync(t, $@"
SELECT e.EmployeeCode, e.FullName, d.DepartmentName, COUNT(*) AS Transactions, COUNT(DISTINCT f.VehicleNumberNormalized) AS Vehicles, SUM(f.Quantity) AS Quantity,
       SUM(f.Amount) AS Amount, SUM(ISNULL(f.DistanceSinceLastKm, 0)) AS DistanceKm, SUM(CASE WHEN f.VerificationStatus = 3 THEN 1 ELSE 0 END) AS Flagged,
       SUM(CASE WHEN f.VerificationStatus = 4 THEN 1 ELSE 0 END) AS Rejected
FROM dbo.AppFuelTransaction AS f JOIN dbo.AppEmployee AS e ON e.EmployeeID = f.EmployeeID LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
WHERE f.TransactionDateLocal BETWEEN @From AND @To AND {s("f.EmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept) AND (@Emp IS NULL OR f.EmployeeID = @Emp)
GROUP BY e.EmployeeCode, e.FullName, d.DepartmentName ORDER BY Amount DESC", dp, ct,
                    "EmployeeCode|Code", "FullName|Name", "DepartmentName|Department", "Transactions|Transactions", "Vehicles|Vehicles", "Quantity|Quantity|0.00",
                    "Amount|Amount ₹|N2", "DistanceKm|Odometer km (sum)", "Flagged|Flagged", "Rejected|Rejected");
                break;
            case "fuel-type":
                await QueryAsync(t, $@"
SELECT CASE f.FuelType WHEN 1 THEN 'Petrol (L)' WHEN 2 THEN 'Diesel (L)' WHEN 3 THEN 'CNG (kg)' END AS FuelType, COUNT(*) AS Transactions, SUM(f.Quantity) AS Quantity,
       SUM(f.Amount) AS Amount, CAST(SUM(f.Amount) / NULLIF(SUM(f.Quantity), 0) AS DECIMAL(9,2)) AS AvgRate
FROM dbo.AppFuelTransaction AS f JOIN dbo.AppEmployee AS e ON e.EmployeeID = f.EmployeeID
WHERE f.TransactionDateLocal BETWEEN @From AND @To AND f.VerificationStatus <> 4 AND {s("f.EmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept)
GROUP BY f.FuelType ORDER BY f.FuelType", dp, ct, "FuelType|Fuel type", "Transactions|Transactions", "Quantity|Quantity|0.00", "Amount|Amount ₹|N2", "AvgRate|Avg rate ₹|0.00");
                break;
            case "fuel-odometer":
                await QueryAsync(t, $@"
SELECT f.DeviceCaptureTimeUtc, e.EmployeeCode, e.FullName, f.OdometerKm, f.PreviousOdometerKm, f.DistanceSinceLastKm, f.Quantity, f.EfficiencyKmPerUnit, f.OdometerCorrected,
       CASE f.VerificationStatus WHEN 0 THEN 'Received' WHEN 1 THEN 'Under verification' WHEN 2 THEN 'Verified' WHEN 3 THEN 'Flagged' WHEN 4 THEN 'Rejected' END AS Verification
FROM dbo.AppFuelTransaction AS f JOIN dbo.AppEmployee AS e ON e.EmployeeID = f.EmployeeID
WHERE f.VehicleID = @Veh AND f.TransactionDateLocal BETWEEN @From AND @To AND {s("f.EmployeeID")}
ORDER BY f.DeviceCaptureTimeUtc", dp, ct,
                    "DeviceCaptureTimeUtc|Time", "EmployeeCode|Code", "FullName|Name", "OdometerKm|Odometer km", "PreviousOdometerKm|Previous km", "DistanceSinceLastKm|Distance km",
                    "Quantity|Quantity|0.00", "EfficiencyKmPerUnit|km/unit", "OdometerCorrected|Corrected", "Verification|Verification");
                break;
            case "fuel-anomalies":
                await QueryAsync(t, $@"
SELECT a.CreatedUtc, a.RuleCode, a.Explanation, a.ScoreContribution, t.VehicleNumber, e.EmployeeCode, e.FullName, t.Quantity, t.Amount, t.EfficiencyKmPerUnit,
       CASE a.Status WHEN 1 THEN 'Open' WHEN 2 THEN 'Acknowledged' WHEN 3 THEN 'Resolved' WHEN 4 THEN 'Dismissed' END AS AlertStatus
FROM dbo.AppFuelFraudAlert AS a JOIN dbo.AppFuelTransaction AS t ON t.FuelTransactionID = a.FuelTransactionID JOIN dbo.AppEmployee AS e ON e.EmployeeID = t.EmployeeID
WHERE t.TransactionDateLocal BETWEEN @From AND @To AND {s("t.EmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept)
ORDER BY a.CreatedUtc DESC", dp, ct,
                    "CreatedUtc|Raised", "RuleCode|Rule", "Explanation|Explanation", "ScoreContribution|Score", "VehicleNumber|Vehicle", "EmployeeCode|Code", "FullName|Name",
                    "Quantity|Quantity|0.00", "Amount|Amount ₹|N2", "EfficiencyKmPerUnit|km/unit", "AlertStatus|Status");
                t.Notes.Add("Rule alerts are flags for review, not proof of fraud.");
                break;
            case "fuel-duplicate-receipts":
                await QueryAsync(t, $@"
SELECT f.BillNumberNormalized, f.DeviceCaptureTimeUtc, e.EmployeeCode, e.FullName, f.VehicleNumber, f.Amount, f.FuelStationName,
       CASE f.VerificationStatus WHEN 0 THEN 'Received' WHEN 1 THEN 'Under verification' WHEN 2 THEN 'Verified' WHEN 3 THEN 'Flagged' WHEN 4 THEN 'Rejected' END AS Verification
FROM dbo.AppFuelTransaction AS f JOIN dbo.AppEmployee AS e ON e.EmployeeID = f.EmployeeID
WHERE f.BillNumberNormalized IN (SELECT x.BillNumberNormalized FROM dbo.AppFuelTransaction AS x
                                 WHERE x.BillNumberNormalized IS NOT NULL AND x.BillNumberNormalized <> '' AND x.TransactionDateLocal BETWEEN @From AND @To
                                 GROUP BY x.BillNumberNormalized HAVING COUNT(*) > 1)
  AND {s("f.EmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept)
ORDER BY f.BillNumberNormalized, f.DeviceCaptureTimeUtc", dp, ct,
                    "BillNumberNormalized|Bill number", "DeviceCaptureTimeUtc|Time", "EmployeeCode|Code", "FullName|Name", "VehicleNumber|Vehicle", "Amount|Amount ₹|N2", "FuelStationName|Station", "Verification|Verification");
                break;
            case "fuel-pending":
                await QueryAsync(t, $@"
SELECT f.DeviceCaptureTimeUtc, e.EmployeeCode, e.FullName, f.VehicleNumber, f.Quantity, f.Amount, f.RiskScore,
       CASE f.VerificationStatus WHEN 0 THEN 'Received' WHEN 1 THEN 'Under verification' WHEN 3 THEN 'Flagged' END AS Verification, f.Flags
FROM dbo.AppFuelTransaction AS f JOIN dbo.AppEmployee AS e ON e.EmployeeID = f.EmployeeID
WHERE f.VerificationStatus IN (0, 1, 3) AND f.TransactionDateLocal BETWEEN @From AND @To AND {s("f.EmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept)
ORDER BY f.RiskScore DESC, f.DeviceCaptureTimeUtc", dp, ct,
                    "DeviceCaptureTimeUtc|Time", "EmployeeCode|Code", "FullName|Name", "VehicleNumber|Vehicle", "Quantity|Quantity|0.00", "Amount|Amount ₹|N2", "RiskScore|Risk", "Verification|Status", "Flags|Flags");
                break;
            case "mgmt-daily-activity":
                await QueryAsync(t, $@"
;WITH k AS (
    SELECT EmployeeID, AttendanceDateLocal AS Day FROM dbo.AppAttendance WHERE AttendanceDateLocal BETWEEN @From AND @To
    UNION SELECT EmployeeID, StartDateLocal FROM dbo.AppDutySession WHERE StartDateLocal BETWEEN @From AND @To
    UNION SELECT EmployeeID, VisitDateLocal FROM dbo.AppVisitMaster WHERE VisitDateLocal BETWEEN @From AND @To
    UNION SELECT EmployeeID, TransactionDateLocal FROM dbo.AppFuelTransaction WHERE TransactionDateLocal BETWEEN @From AND @To)
SELECT k.Day, e.EmployeeCode, e.FullName, d.DepartmentName,
  (SELECT MIN(a.DeviceCaptureTimeUtc) FROM dbo.AppAttendance AS a WHERE a.EmployeeID = k.EmployeeID AND a.AttendanceDateLocal = k.Day AND a.AttendanceType = 1 AND a.VerificationStatus <> 4) AS CheckInUtc,
  (SELECT MAX(a.DeviceCaptureTimeUtc) FROM dbo.AppAttendance AS a WHERE a.EmployeeID = k.EmployeeID AND a.AttendanceDateLocal = k.Day AND a.AttendanceType = 2 AND a.VerificationStatus <> 4) AS CheckOutUtc,
  (SELECT COUNT(*) FROM dbo.AppDutySession AS s WHERE s.EmployeeID = k.EmployeeID AND s.StartDateLocal = k.Day) AS DutySessions,
  (SELECT SUM(s.PointsReceived) FROM dbo.AppDutySession AS s WHERE s.EmployeeID = k.EmployeeID AND s.StartDateLocal = k.Day) AS GpsPoints,
  (SELECT SUM(s.GpsDistanceKm) FROM dbo.AppDutySession AS s WHERE s.EmployeeID = k.EmployeeID AND s.StartDateLocal = k.Day) AS GpsKm,
  (SELECT COUNT(*) FROM dbo.AppVisitMaster AS v WHERE v.EmployeeID = k.EmployeeID AND v.VisitDateLocal = k.Day) AS Visits,
  (SELECT COUNT(*) FROM dbo.AppVisitMaster AS v WHERE v.EmployeeID = k.EmployeeID AND v.VisitDateLocal = k.Day AND v.Status = 3) AS VisitsCompleted,
  (SELECT COUNT(*) FROM dbo.AppFuelTransaction AS f WHERE f.EmployeeID = k.EmployeeID AND f.TransactionDateLocal = k.Day) AS FuelEntries,
  (SELECT SUM(f.Amount) FROM dbo.AppFuelTransaction AS f WHERE f.EmployeeID = k.EmployeeID AND f.TransactionDateLocal = k.Day AND f.VerificationStatus <> 4) AS FuelAmount
FROM k JOIN dbo.AppEmployee AS e ON e.EmployeeID = k.EmployeeID LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
WHERE {s("k.EmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept) AND (@Emp IS NULL OR k.EmployeeID = @Emp)
ORDER BY k.Day DESC, e.FullName", dp, ct,
                    "Day|Date", "EmployeeCode|Code", "FullName|Name", "DepartmentName|Department", "CheckInUtc|Check-in", "CheckOutUtc|Check-out", "DutySessions|Duty sessions",
                    "GpsPoints|GPS points", "GpsKm|GPS-estimated km (not odometer)|0.0", "Visits|Visits", "VisitsCompleted|Completed", "FuelEntries|Fuel entries", "FuelAmount|Fuel ₹|N2");
                break;
            case "mgmt-department":
                await QueryAsync(t, $@"
SELECT d.DepartmentCode, d.DepartmentName,
  (SELECT COUNT(*) FROM dbo.AppEmployee AS e WHERE e.DepartmentID = d.DepartmentID AND e.IsActive = 1 AND {s("e.EmployeeID")}) AS ActiveEmployees,
  (SELECT COUNT(*) FROM (SELECT DISTINCT a.EmployeeID, a.AttendanceDateLocal FROM dbo.AppAttendance AS a JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.EmployeeID
     WHERE e.DepartmentID = d.DepartmentID AND a.AttendanceType = 1 AND a.VerificationStatus <> 4 AND a.AttendanceDateLocal BETWEEN @From AND @To AND {s("e.EmployeeID")}) AS x) AS AttendanceDays,
  (SELECT COUNT(*) FROM dbo.AppVisitMaster AS v JOIN dbo.AppEmployee AS e ON e.EmployeeID = v.EmployeeID WHERE e.DepartmentID = d.DepartmentID AND v.Status = 3 AND v.VisitDateLocal BETWEEN @From AND @To AND {s("e.EmployeeID")}) AS VisitsCompleted,
  (SELECT ISNULL(SUM(f.Amount), 0) FROM dbo.AppFuelTransaction AS f JOIN dbo.AppEmployee AS e ON e.EmployeeID = f.EmployeeID WHERE e.DepartmentID = d.DepartmentID AND f.VerificationStatus <> 4 AND f.TransactionDateLocal BETWEEN @From AND @To AND {s("e.EmployeeID")}) AS FuelAmount,
  (SELECT COUNT(*) FROM dbo.AppAttendance AS a JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.EmployeeID WHERE e.DepartmentID = d.DepartmentID AND a.VerificationStatus = 3 AND a.AttendanceDateLocal BETWEEN @From AND @To AND {s("e.EmployeeID")})
  + (SELECT COUNT(*) FROM dbo.AppVisitMaster AS v JOIN dbo.AppEmployee AS e ON e.EmployeeID = v.EmployeeID WHERE e.DepartmentID = d.DepartmentID AND v.VerificationStatus = 3 AND v.VisitDateLocal BETWEEN @From AND @To AND {s("e.EmployeeID")})
  + (SELECT COUNT(*) FROM dbo.AppFuelTransaction AS f JOIN dbo.AppEmployee AS e ON e.EmployeeID = f.EmployeeID WHERE e.DepartmentID = d.DepartmentID AND f.VerificationStatus = 3 AND f.TransactionDateLocal BETWEEN @From AND @To AND {s("e.EmployeeID")}) AS Flagged,
  (SELECT COUNT(*) FROM dbo.AppAlert AS al JOIN dbo.AppEmployee AS e ON e.EmployeeID = al.EmployeeID WHERE e.DepartmentID = d.DepartmentID AND al.Status IN (1, 2) AND {s("e.EmployeeID")}) AS OpenAlerts
FROM dbo.AppDepartment AS d WHERE d.IsActive = 1 AND (@Dept IS NULL OR d.DepartmentID = @Dept) ORDER BY d.DepartmentName", dp, ct,
                    "DepartmentCode|Code", "DepartmentName|Department", "ActiveEmployees|Active employees", "AttendanceDays|Attendance days", "VisitsCompleted|Visits completed",
                    "FuelAmount|Fuel ₹|N2", "Flagged|Flagged items", "OpenAlerts|Open alerts (now)");
                break;
            case "mgmt-expense":
                await QueryAsync(t, $@"
SELECT ISNULL(d.DepartmentName, N'—') AS DepartmentName, e.EmployeeCode, e.FullName, COUNT(*) AS Transactions, SUM(f.Quantity) AS Quantity, SUM(f.Amount) AS Amount,
       SUM(CASE WHEN f.VerificationStatus = 2 THEN f.Amount ELSE 0 END) AS VerifiedAmount, SUM(CASE WHEN f.VerificationStatus IN (0, 1, 3) THEN f.Amount ELSE 0 END) AS UnverifiedAmount
FROM dbo.AppFuelTransaction AS f JOIN dbo.AppEmployee AS e ON e.EmployeeID = f.EmployeeID LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
WHERE f.VerificationStatus <> 4 AND f.TransactionDateLocal BETWEEN @From AND @To AND {s("f.EmployeeID")} AND (@Dept IS NULL OR e.DepartmentID = @Dept)
GROUP BY d.DepartmentName, e.EmployeeCode, e.FullName ORDER BY d.DepartmentName, Amount DESC", dp, ct,
                    "DepartmentName|Department", "EmployeeCode|Code", "FullName|Name", "Transactions|Transactions", "Quantity|Quantity|0.00", "Amount|Amount ₹|N2",
                    "VerifiedAmount|Verified ₹|N2", "UnverifiedAmount|Not yet verified ₹|N2");
                t.Notes.Add("Fuel is currently the only field expense recorded by the system. Rejected transactions are excluded.");
                break;
            case "mgmt-exceptions":
            {
                var (fromUtc, toUtc) = time.DayRangeUtc(p.From.Value, p.To.Value);
                dp.Add("FromUtc", fromUtc); dp.Add("ToUtc", toUtc);
                var alertScope = scope.IsAll ? "1 = 1" : "(al.EmployeeID IS NOT NULL AND " + s("al.EmployeeID") + ")";
                await QueryAsync(t, $@"
SELECT al.FirstSeenUtc, al.LastSeenUtc, al.AlertType, al.Severity, al.Title, e.EmployeeCode, e.FullName, al.OccurrenceCount,
       CASE al.Status WHEN 1 THEN 'Open' WHEN 2 THEN 'Acknowledged' WHEN 3 THEN 'Resolved' WHEN 4 THEN 'Dismissed' END AS AlertStatus, al.ResolutionRemarks
FROM dbo.AppAlert AS al LEFT JOIN dbo.AppEmployee AS e ON e.EmployeeID = al.EmployeeID
WHERE al.LastSeenUtc >= @FromUtc AND al.FirstSeenUtc < @ToUtc AND {alertScope} AND (@Dept IS NULL OR al.DepartmentID = @Dept OR e.DepartmentID = @Dept)
ORDER BY al.Severity DESC, al.LastSeenUtc DESC", dp, ct,
                    "FirstSeenUtc|First seen", "LastSeenUtc|Last seen", "AlertType|Type", "Severity|Severity", "Title|Title", "EmployeeCode|Code", "FullName|Name",
                    "OccurrenceCount|Occurrences", "AlertStatus|Status", "ResolutionRemarks|Remarks");
                foreach (var row in t.Rows)
                {
                    row[2] = row[2] is short at ? Labels.AlertType(at) : row[2];
                    row[3] = row[3] is byte sv ? Labels.Severity(sv) : row[3];
                }
                break;
            }
            case "mgmt-sync-health":
                await ProcAsync(t, "dbo.usp_Report_SyncHealth", new { OnlyProblems = false, DepartmentID = dept }, scope, ct,
                    "EmployeeCode|Code", "FullName|Name", "Model|Device", "AppVersion|App", "HasSyncProblem|Sync problem", "LastHeartbeatUtc|Last heartbeat",
                    "LastSuccessfulSyncUtc|Last sync", "PendingTransactions|Pending tx", "PendingGpsPoints|Pending GPS", "PendingEvidence|Pending evidence",
                    "MissingEvidenceOver1h|Missing evidence > 1 h", "ApiErrors24h|API errors 24 h", "LastErrorCode|Last error", "LastSyncError|Last sync error");
                break;
            default:
                throw new ReviewException("Unknown report.");
        }
        return t;
    }

    private string Period(ReportDefinition def, ReportParams p) =>
        def.Inputs.HasFlag(ReportInputs.Range) ? $"{p.From:dd-MMM-yyyy} – {p.To:dd-MMM-yyyy}"
        : def.Inputs.HasFlag(ReportInputs.Date) ? $"{p.Date:dd-MMM-yyyy}" : $"as of {time.Format(DateTime.UtcNow)}";

    private async Task QueryAsync(ReportTable t, string sql, DynamicParameters p, CancellationToken ct, params string[] cols)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync(new CommandDefinition(sql, p, cancellationToken: ct, commandTimeout: 180));
        Fill(t, rows.Cast<IDictionary<string, object?>>(), cols, null);
    }

    private async Task ProcAsync(ReportTable t, string proc, object args, DataScope? scope, CancellationToken ct, params string[] cols)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = (await cn.QueryAsync(new CommandDefinition(proc, args, commandType: CommandType.StoredProcedure, cancellationToken: ct, commandTimeout: 180)))
            .Cast<IDictionary<string, object?>>();
        // Procedures accept department only: team/self scopes are applied to the returned rows.
        if (scope is not null && scope.Kind is "team" or "self")
            rows = rows.Where(r => r.TryGetValue("EmployeeID", out var id) && id is int e && scope.Allows(e, null));
        Fill(t, rows, cols, scope);
    }

    private void Fill(ReportTable t, IEnumerable<IDictionary<string, object?>> rows, string[] cols, DataScope? _)
    {
        foreach (var c in cols)
        {
            var parts = c.Split('|');
            var key = parts[0];
            var header = parts[1] + (key.EndsWith("Utc", StringComparison.Ordinal) ? " (local)" : "");
            t.Col(key, header, parts.Length > 2 ? parts[2] : null);
        }
        foreach (var r in rows)
        {
            var values = new object?[t.Columns.Count];
            for (var i = 0; i < t.Columns.Count; i++)
            {
                r.TryGetValue(t.Columns[i].Key, out var v);
                if (v is DateTime dt && t.Columns[i].Key.EndsWith("Utc", StringComparison.Ordinal)) v = time.ToLocal(dt);
                values[i] = v;
            }
            t.Rows.Add(values);
        }
        // numeric alignment
        for (var i = 0; i < t.Columns.Count; i++)
        {
            var sample = t.Rows.Select(r => r[i]).FirstOrDefault(v => v is not null);
            if (sample is int or long or short or decimal or double or byte)
                t.Columns[i] = t.Columns[i] with { Numeric = true };
        }
    }
}
