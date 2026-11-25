using System.Data;
using Dapper;
using Orient.Admin.Security;

namespace Orient.Admin.Data;

public sealed class KpiRow
{
    public DateTime DateLocal { get; set; }
    public DateTime GeneratedUtc { get; set; }
    public int ActiveEmployees { get; set; }
    public int FieldEmployees { get; set; }
    public int EmployeesOnDuty { get; set; }
    public int AttendancePresentToday { get; set; }
    public int AttendanceMissingToday { get; set; }
    public int GpsFreshCount { get; set; }
    public int GpsStaleCount { get; set; }
    public int GpsNoFixCount { get; set; }
    public int VisitsCompletedToday { get; set; }
    public int VisitsInProgressToday { get; set; }
    public int VisitsPendingToday { get; set; }
    public int VisitsMissedToday { get; set; }
    public int FuelTransactionsToday { get; set; }
    public decimal FuelCostToday { get; set; }
    public decimal FuelQuantityToday { get; set; }
    public int PendingVerification { get; set; }
    public int FlaggedForReview { get; set; }
    public int SuspiciousEntriesToday { get; set; }
    public int OpenAlerts { get; set; }
    public int HighOrCriticalOpenAlerts { get; set; }
    public int DevicesWithSyncProblems { get; set; }
    public int DevicesPendingApproval { get; set; }
    public int EvidenceMissingOver1h { get; set; }
    /// <summary>"usp_Dashboard_Kpis" or "scoped query" — shown on the page for transparency.</summary>
    public string Source { get; set; } = "";
}

public sealed class DashboardFilter
{
    public DateTime Date { get; set; }
    public int? DepartmentId { get; set; }
    public int? EmployeeId { get; set; }
    public int? LocationId { get; set; }
    public int? VehicleId { get; set; }
}

public sealed class AlertBrief
{
    public long AlertID { get; set; }
    public short AlertType { get; set; }
    public byte Severity { get; set; }
    public byte Status { get; set; }
    public string Title { get; set; } = "";
    public string? EmployeeName { get; set; }
    public string? EmployeeCode { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public int OccurrenceCount { get; set; }
}

public sealed class TrendPoint
{
    public DateTime Day { get; set; }
    public int Present { get; set; }
    public int VisitsCompleted { get; set; }
    public decimal FuelCost { get; set; }
}

public sealed class DashboardRepository(Db db)
{
    /// <summary>
    /// Uses dbo.usp_Dashboard_Kpis when the viewer's scope is "all"/"dept" and no employee/location filter is set
    /// (the procedure only accepts date + department). Otherwise runs the same KPI definitions over the scoped
    /// employee set (team/self scope, employee or reporting-location filter). The vehicle filter narrows the fuel KPIs.
    /// </summary>
    public async Task<KpiRow> KpisAsync(DashboardFilter f, DataScope scope, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        var dept = f.DepartmentId;
        if (scope.Kind == "dept") dept = scope.DepartmentId ?? -1;
        var canUseProc = (scope.Kind is "all" or "dept") && f.EmployeeId is null && f.LocationId is null
                         && (scope.Kind == "all" || f.DepartmentId is null || f.DepartmentId == scope.DepartmentId);
        KpiRow row;
        if (canUseProc)
        {
            row = await cn.QuerySingleAsync<KpiRow>(new CommandDefinition("dbo.usp_Dashboard_Kpis",
                new { DateLocal = f.Date.Date, DepartmentID = dept }, commandType: CommandType.StoredProcedure, cancellationToken: ct));
            row.Source = "usp_Dashboard_Kpis";
            if (f.VehicleId is not null)
            {
                var fuel = await cn.QuerySingleAsync<(int C, decimal A, decimal Q)>(new CommandDefinition(@"
SELECT COUNT(*), ISNULL(SUM(f.Amount),0), ISNULL(SUM(f.Quantity),0) FROM dbo.AppFuelTransaction AS f JOIN dbo.AppEmployee AS e ON e.EmployeeID = f.EmployeeID
WHERE f.TransactionDateLocal = @d AND f.VerificationStatus <> 4 AND f.VehicleID = @v AND e.IsActive = 1 AND (@dept IS NULL OR e.DepartmentID = @dept)",
                    new { d = f.Date.Date, v = f.VehicleId, dept }, cancellationToken: ct));
                row.FuelTransactionsToday = fuel.C; row.FuelCostToday = fuel.A; row.FuelQuantityToday = fuel.Q;
                row.Source += " + vehicle filter";
            }
            return row;
        }

        var p = scope.AddTo(new DynamicParameters());
        p.Add("DateLocal", f.Date.Date);
        p.Add("DepartmentID", f.DepartmentId);
        p.Add("EmployeeID", f.EmployeeId);
        p.Add("LocationID", f.LocationId);
        p.Add("VehicleID", f.VehicleId);
        row = await cn.QuerySingleAsync<KpiRow>(new CommandDefinition(ScopedKpiSql.Replace("{SCOPE}", scope.Sql("e.EmployeeID")), p, cancellationToken: ct));
        row.Source = "scoped query (same definitions as usp_Dashboard_Kpis)";
        return row;
    }

    public async Task<IReadOnlyList<AlertBrief>> OpenAlertsAsync(DataScope scope, int? departmentId, int top, CancellationToken ct)
    {
        var p = scope.AddTo(new DynamicParameters());
        p.Add("top", top); p.Add("dept", departmentId);
        using var cn = await db.OpenAsync(ct);
        var scopeSql = scope.IsAll ? "1 = 1" : "(a.EmployeeID IS NOT NULL AND " + scope.Sql("a.EmployeeID") + ")";
        return (await cn.QueryAsync<AlertBrief>(new CommandDefinition($@"
SELECT TOP (@top) a.AlertID, a.AlertType, a.Severity, a.Status, a.Title, e.FullName AS EmployeeName, e.EmployeeCode, a.LastSeenUtc, a.OccurrenceCount
FROM dbo.AppAlert AS a LEFT JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.EmployeeID
WHERE a.Status IN (1, 2) AND {scopeSql} AND (@dept IS NULL OR a.DepartmentID = @dept OR e.DepartmentID = @dept)
ORDER BY a.Severity DESC, a.LastSeenUtc DESC", p, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<TrendPoint>> TrendAsync(DataScope scope, DateTime toDate, int days, int? departmentId, CancellationToken ct)
    {
        var p = scope.AddTo(new DynamicParameters());
        p.Add("from", toDate.Date.AddDays(-(days - 1))); p.Add("to", toDate.Date); p.Add("dept", departmentId);
        using var cn = await db.OpenAsync(ct);
        var s = scope.Sql("e.EmployeeID");
        return (await cn.QueryAsync<TrendPoint>(new CommandDefinition($@"
;WITH d AS (SELECT @from AS Day UNION ALL SELECT DATEADD(DAY, 1, Day) FROM d WHERE Day < @to)
SELECT d.Day,
  (SELECT COUNT(DISTINCT a.EmployeeID) FROM dbo.AppAttendance AS a JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.EmployeeID
    WHERE a.AttendanceDateLocal = d.Day AND a.AttendanceType = 1 AND a.VerificationStatus <> 4 AND {s} AND (@dept IS NULL OR e.DepartmentID = @dept)) AS Present,
  (SELECT COUNT(*) FROM dbo.AppVisitMaster AS v JOIN dbo.AppEmployee AS e ON e.EmployeeID = v.EmployeeID
    WHERE v.VisitDateLocal = d.Day AND v.Status = 3 AND {s} AND (@dept IS NULL OR e.DepartmentID = @dept)) AS VisitsCompleted,
  (SELECT ISNULL(SUM(f.Amount), 0) FROM dbo.AppFuelTransaction AS f JOIN dbo.AppEmployee AS e ON e.EmployeeID = f.EmployeeID
    WHERE f.TransactionDateLocal = d.Day AND f.VerificationStatus <> 4 AND {s} AND (@dept IS NULL OR e.DepartmentID = @dept)) AS FuelCost
FROM d ORDER BY d.Day OPTION (MAXRECURSION 400);", p, cancellationToken: ct))).ToList();
    }

    private const string ScopedKpiSql = @"
SET NOCOUNT ON;
DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
CREATE TABLE #E (EmployeeID INT NOT NULL PRIMARY KEY, IsFieldEmployee BIT NOT NULL);
INSERT #E (EmployeeID, IsFieldEmployee)
SELECT e.EmployeeID, e.IsFieldEmployee FROM dbo.AppEmployee AS e
WHERE e.IsActive = 1 AND {SCOPE}
  AND (@DepartmentID IS NULL OR e.DepartmentID = @DepartmentID)
  AND (@EmployeeID IS NULL OR e.EmployeeID = @EmployeeID)
  AND (@LocationID IS NULL OR EXISTS (SELECT 1 FROM dbo.AppEmployeeLocation AS el WHERE el.EmployeeID = e.EmployeeID AND el.ReportingLocationID = @LocationID));

SELECT @DateLocal AS DateLocal, @Now AS GeneratedUtc,
  (SELECT COUNT(*) FROM #E) AS ActiveEmployees,
  (SELECT COUNT(*) FROM #E WHERE IsFieldEmployee = 1) AS FieldEmployees,
  (SELECT COUNT(DISTINCT s.EmployeeID) FROM dbo.AppDutySession AS s JOIN #E AS e ON e.EmployeeID = s.EmployeeID WHERE s.Status = 1) AS EmployeesOnDuty,
  (SELECT COUNT(DISTINCT a.EmployeeID) FROM dbo.AppAttendance AS a JOIN #E AS e ON e.EmployeeID = a.EmployeeID
     WHERE a.AttendanceDateLocal = @DateLocal AND a.AttendanceType = 1 AND a.VerificationStatus <> 4) AS AttendancePresentToday,
  (SELECT COUNT(*) FROM #E AS e WHERE e.IsFieldEmployee = 1 AND NOT EXISTS (SELECT 1 FROM dbo.AppAttendance AS a WHERE a.EmployeeID = e.EmployeeID
     AND a.AttendanceDateLocal = @DateLocal AND a.AttendanceType = 1 AND a.VerificationStatus <> 4)) AS AttendanceMissingToday,
  ISNULL(g.Fresh, 0) AS GpsFreshCount, ISNULL(g.Stale, 0) AS GpsStaleCount, ISNULL(g.NoGps, 0) AS GpsNoFixCount,
  (SELECT COUNT(*) FROM dbo.AppVisitMaster AS v JOIN #E AS e ON e.EmployeeID = v.EmployeeID WHERE v.VisitDateLocal = @DateLocal AND v.Status = 3) AS VisitsCompletedToday,
  (SELECT COUNT(*) FROM dbo.AppVisitMaster AS v JOIN #E AS e ON e.EmployeeID = v.EmployeeID WHERE v.VisitDateLocal = @DateLocal AND v.Status = 2) AS VisitsInProgressToday,
  (SELECT COUNT(*) FROM dbo.AppVisitAssignment AS s JOIN #E AS e ON e.EmployeeID = s.AssignedEmployeeID WHERE s.PlannedDateLocal = @DateLocal AND s.Status = 1) AS VisitsPendingToday,
  (SELECT COUNT(*) FROM dbo.AppVisitAssignment AS s JOIN #E AS e ON e.EmployeeID = s.AssignedEmployeeID WHERE s.PlannedDateLocal = @DateLocal AND s.Status = 6) AS VisitsMissedToday,
  ISNULL(fu.C, 0) AS FuelTransactionsToday, ISNULL(fu.A, 0) AS FuelCostToday, ISNULL(fu.Q, 0) AS FuelQuantityToday,
  (SELECT COUNT(*) FROM dbo.AppAttendance AS a JOIN #E AS e ON e.EmployeeID = a.EmployeeID WHERE a.VerificationStatus IN (0, 1))
   + (SELECT COUNT(*) FROM dbo.AppVisitMaster AS v JOIN #E AS e ON e.EmployeeID = v.EmployeeID WHERE v.VerificationStatus IN (0, 1))
   + (SELECT COUNT(*) FROM dbo.AppFuelTransaction AS f JOIN #E AS e ON e.EmployeeID = f.EmployeeID WHERE f.VerificationStatus IN (0, 1)) AS PendingVerification,
  (SELECT COUNT(*) FROM dbo.AppAttendance AS a JOIN #E AS e ON e.EmployeeID = a.EmployeeID WHERE a.VerificationStatus = 3)
   + (SELECT COUNT(*) FROM dbo.AppVisitMaster AS v JOIN #E AS e ON e.EmployeeID = v.EmployeeID WHERE v.VerificationStatus = 3)
   + (SELECT COUNT(*) FROM dbo.AppFuelTransaction AS f JOIN #E AS e ON e.EmployeeID = f.EmployeeID WHERE f.VerificationStatus = 3) AS FlaggedForReview,
  (SELECT COUNT(*) FROM dbo.AppAttendance AS a JOIN #E AS e ON e.EmployeeID = a.EmployeeID WHERE a.AttendanceDateLocal = @DateLocal AND (a.VerificationStatus = 3 OR a.RiskLevel >= 3))
   + (SELECT COUNT(*) FROM dbo.AppVisitMaster AS v JOIN #E AS e ON e.EmployeeID = v.EmployeeID WHERE v.VisitDateLocal = @DateLocal AND (v.VerificationStatus = 3 OR v.RiskLevel >= 3))
   + (SELECT COUNT(*) FROM dbo.AppFuelTransaction AS f JOIN #E AS e ON e.EmployeeID = f.EmployeeID WHERE f.TransactionDateLocal = @DateLocal AND (f.VerificationStatus = 3 OR f.RiskLevel >= 3)) AS SuspiciousEntriesToday,
  (SELECT COUNT(*) FROM dbo.AppAlert AS a WHERE a.Status IN (1, 2) AND a.EmployeeID IN (SELECT EmployeeID FROM #E)) AS OpenAlerts,
  (SELECT COUNT(*) FROM dbo.AppAlert AS a WHERE a.Status IN (1, 2) AND a.Severity >= 3 AND a.EmployeeID IN (SELECT EmployeeID FROM #E)) AS HighOrCriticalOpenAlerts,
  (SELECT COUNT(*) FROM dbo.vw_AppDeviceSyncHealth AS h JOIN #E AS e ON e.EmployeeID = h.EmployeeID WHERE h.HasSyncProblem = 1) AS DevicesWithSyncProblems,
  (SELECT COUNT(*) FROM dbo.AppDeviceRegistration AS d JOIN #E AS e ON e.EmployeeID = d.EmployeeID WHERE d.Status = 0) AS DevicesPendingApproval,
  (SELECT COUNT(*) FROM dbo.AppEvidence AS ev JOIN #E AS e ON e.EmployeeID = ev.EmployeeID WHERE ev.ReceivedUtc IS NULL AND ev.DeclaredUtc < DATEADD(HOUR, -1, @Now)) AS EvidenceMissingOver1h
FROM (SELECT 1 AS One) AS one
OUTER APPLY (
  SELECT SUM(CASE WHEN x.AgeSeconds IS NOT NULL AND x.AgeSeconds <= x.Threshold THEN 1 ELSE 0 END) AS Fresh,
         SUM(CASE WHEN x.AgeSeconds > x.Threshold THEN 1 ELSE 0 END) AS Stale,
         SUM(CASE WHEN x.AgeSeconds IS NULL THEN 1 ELSE 0 END) AS NoGps
  FROM (SELECT DISTINCT s.EmployeeID FROM dbo.AppDutySession AS s JOIN #E AS e ON e.EmployeeID = s.EmployeeID WHERE s.Status = 1) AS d
  LEFT JOIN dbo.AppEmployeeLastLocation AS ll ON ll.EmployeeID = d.EmployeeID
  CROSS APPLY (SELECT DATEDIFF(SECOND, ll.DeviceCaptureTimeUtc, @Now) AS AgeSeconds,
                      dbo.ufn_AppSettings_GetInt('GPSUpdateIntervalSeconds', d.EmployeeID, 300)
                        * dbo.ufn_AppSettings_GetDecimal('StaleLocationFactor', d.EmployeeID, 2) AS Threshold) AS x) AS g
OUTER APPLY (
  SELECT COUNT(*) AS C, SUM(f.Amount) AS A, SUM(f.Quantity) AS Q
  FROM dbo.AppFuelTransaction AS f JOIN #E AS e ON e.EmployeeID = f.EmployeeID
  WHERE f.TransactionDateLocal = @DateLocal AND f.VerificationStatus <> 4 AND (@VehicleID IS NULL OR f.VehicleID = @VehicleID)) AS fu;
DROP TABLE #E;";
}
