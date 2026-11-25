-- orient:reapply-on-change
-- =====================================================================================================
-- 0012_Procedures_Reports.sql  —  Reports and dashboard KPIs (read-only; SQL Server 2014 syntax)
-- Local business dates (…Local DATE) are supplied by the caller (API converts with TimeZoneId setting).
-- =====================================================================================================

-- Procedures/views/filtered indexes require these; set explicitly so the script is safe in sqlcmd/SSMS too.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.usp_Report_DailyAttendance', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Report_DailyAttendance;
GO
/* One row per employee (active, or with attendance that day) for @DateLocal.
   AttendanceStatus: Present | CheckedInOnly | CheckOutOnly | Absent */
CREATE PROCEDURE dbo.usp_Report_DailyAttendance
    @DateLocal    DATE,
    @DepartmentID INT = NULL
AS
BEGIN
    SET NOCOUNT ON;

    SELECT e.EmployeeID, e.EmployeeCode, e.FullName, e.FullNameHindi, e.DepartmentID, dep.DepartmentName, e.Designation, e.IsFieldEmployee,
           ci.AttendanceID AS CheckInAttendanceID, ci.DeviceCaptureTimeUtc AS FirstCheckInUtc, ci.Category AS CheckInCategory,
           rl.LocationName AS CheckInLocationName, ci.InsideGeofence AS CheckInInsideGeofence, ci.DistanceFromLocationMeters AS CheckInDistanceMeters,
           ci.Latitude AS CheckInLatitude, ci.Longitude AS CheckInLongitude, ci.AccuracyMeters AS CheckInAccuracyMeters,
           co.AttendanceID AS CheckOutAttendanceID, co.DeviceCaptureTimeUtc AS LastCheckOutUtc,
           CASE WHEN ci.DeviceCaptureTimeUtc IS NOT NULL AND co.DeviceCaptureTimeUtc > ci.DeviceCaptureTimeUtc
                THEN DATEDIFF(MINUTE, ci.DeviceCaptureTimeUtc, co.DeviceCaptureTimeUtc) END AS WorkedMinutes,
           ISNULL(agg.CheckInCount, 0) AS CheckInCount, ISNULL(agg.CheckOutCount, 0) AS CheckOutCount,
           ISNULL(agg.MaxRiskLevel, 0) AS MaxRiskLevel, ISNULL(agg.FlaggedCount, 0) AS FlaggedCount,
           ISNULL(agg.PendingCount, 0) AS PendingVerificationCount, ISNULL(agg.OfflineCount, 0) AS CapturedOfflineCount,
           CASE WHEN ISNULL(agg.CheckInCount, 0) > 0 AND ISNULL(agg.CheckOutCount, 0) > 0 THEN 'Present'
                WHEN ISNULL(agg.CheckInCount, 0) > 0 THEN 'CheckedInOnly'
                WHEN ISNULL(agg.CheckOutCount, 0) > 0 THEN 'CheckOutOnly'
                ELSE 'Absent' END AS AttendanceStatus
    FROM dbo.AppEmployee AS e
    LEFT JOIN dbo.AppDepartment AS dep ON dep.DepartmentID = e.DepartmentID
    OUTER APPLY (SELECT SUM(CASE WHEN a.AttendanceType = 1 THEN 1 ELSE 0 END) AS CheckInCount,
                        SUM(CASE WHEN a.AttendanceType = 2 THEN 1 ELSE 0 END) AS CheckOutCount,
                        MAX(a.RiskLevel) AS MaxRiskLevel,
                        SUM(CASE WHEN a.VerificationStatus = 3 THEN 1 ELSE 0 END) AS FlaggedCount,
                        SUM(CASE WHEN a.VerificationStatus IN (0, 1) THEN 1 ELSE 0 END) AS PendingCount,
                        SUM(CASE WHEN a.CapturedOffline = 1 THEN 1 ELSE 0 END) AS OfflineCount
                 FROM dbo.AppAttendance AS a
                 WHERE a.EmployeeID = e.EmployeeID AND a.AttendanceDateLocal = @DateLocal AND a.VerificationStatus <> 4) AS agg
    OUTER APPLY (SELECT TOP (1) a.AttendanceID, a.DeviceCaptureTimeUtc, a.Category, a.ReportingLocationID, a.InsideGeofence,
                        a.DistanceFromLocationMeters, a.Latitude, a.Longitude, a.AccuracyMeters
                 FROM dbo.AppAttendance AS a
                 WHERE a.EmployeeID = e.EmployeeID AND a.AttendanceDateLocal = @DateLocal AND a.AttendanceType = 1 AND a.VerificationStatus <> 4
                 ORDER BY a.DeviceCaptureTimeUtc) AS ci
    OUTER APPLY (SELECT TOP (1) a.AttendanceID, a.DeviceCaptureTimeUtc
                 FROM dbo.AppAttendance AS a
                 WHERE a.EmployeeID = e.EmployeeID AND a.AttendanceDateLocal = @DateLocal AND a.AttendanceType = 2 AND a.VerificationStatus <> 4
                 ORDER BY a.DeviceCaptureTimeUtc DESC) AS co
    LEFT JOIN dbo.AppReportingLocation AS rl ON rl.ReportingLocationID = ci.ReportingLocationID
    WHERE (@DepartmentID IS NULL OR e.DepartmentID = @DepartmentID)
      AND (e.IsActive = 1 OR agg.CheckInCount > 0 OR agg.CheckOutCount > 0)
      AND (e.DateOfJoiningLocal IS NULL OR e.DateOfJoiningLocal <= @DateLocal)
    ORDER BY dep.DepartmentName, e.EmployeeCode;
END;
GO

IF OBJECT_ID(N'dbo.usp_Report_MissingAttendance', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Report_MissingAttendance;
GO
/* Active employees without any (non-rejected) check-in on @DateLocal. HasPendingDeviceData = the app reported unsynced
   transactions at its last heartbeat (attendance may exist offline — do not treat as absent yet). */
CREATE PROCEDURE dbo.usp_Report_MissingAttendance
    @DateLocal    DATE,
    @DepartmentID INT = NULL
AS
BEGIN
    SET NOCOUNT ON;

    SELECT e.EmployeeID, e.EmployeeCode, e.FullName, e.FullNameHindi, e.DepartmentID, dep.DepartmentName, e.Designation,
           e.Mobile, e.IsFieldEmployee, e.ManagerEmployeeID, mgr.FullName AS ManagerName,
           ll.DeviceCaptureTimeUtc AS LastFixUtc, ll.LastServerContactUtc,
           dev.LastHeartbeatUtc, dev.LastSuccessfulSyncUtc, ISNULL(dev.PendingTransactions, 0) AS PendingTransactions,
           CAST(CASE WHEN ISNULL(dev.PendingTransactions, 0) > 0 THEN 1 ELSE 0 END AS BIT) AS HasPendingDeviceData,
           CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.AppDutySession AS s WHERE s.EmployeeID = e.EmployeeID AND s.StartDateLocal = @DateLocal)
                     THEN 1 ELSE 0 END AS BIT) AS StartedDutyToday
    FROM dbo.AppEmployee AS e
    LEFT JOIN dbo.AppDepartment AS dep ON dep.DepartmentID = e.DepartmentID
    LEFT JOIN dbo.AppEmployee AS mgr ON mgr.EmployeeID = e.ManagerEmployeeID
    LEFT JOIN dbo.AppEmployeeLastLocation AS ll ON ll.EmployeeID = e.EmployeeID
    OUTER APPLY (SELECT MAX(d.LastHeartbeatUtc) AS LastHeartbeatUtc, MAX(d.LastSuccessfulSyncUtc) AS LastSuccessfulSyncUtc,
                        SUM(ISNULL(d.PendingTransactions, 0)) AS PendingTransactions
                 FROM dbo.AppDeviceRegistration AS d WHERE d.EmployeeID = e.EmployeeID AND d.Status = 1) AS dev
    WHERE e.IsActive = 1
      AND (@DepartmentID IS NULL OR e.DepartmentID = @DepartmentID)
      AND (e.DateOfJoiningLocal IS NULL OR e.DateOfJoiningLocal <= @DateLocal)
      AND NOT EXISTS (SELECT 1 FROM dbo.AppAttendance AS a
                      WHERE a.EmployeeID = e.EmployeeID AND a.AttendanceDateLocal = @DateLocal
                        AND a.AttendanceType = 1 AND a.VerificationStatus <> 4)
    ORDER BY dep.DepartmentName, e.EmployeeCode;
END;
GO

IF OBJECT_ID(N'dbo.usp_Report_FuelByVehicle', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Report_FuelByVehicle;
GO
/* Fuel totals per vehicle between two local dates (inclusive). Rejected transactions are excluded from totals.
   ComputedEfficiencyKmPerUnit = odometer distance / fuel bought after the first fill in the period (full-to-full approximation). */
CREATE PROCEDURE dbo.usp_Report_FuelByVehicle
    @FromLocal    DATE,
    @ToLocal      DATE,
    @VehicleID    INT = NULL,
    @DepartmentID INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF @ToLocal < @FromLocal THROW 50500, N'usp_Report_FuelByVehicle: @ToLocal must be >= @FromLocal.', 1;

    ;WITH f AS
    (
        SELECT t.*, ISNULL(v.RegistrationNormalized, t.VehicleNumberNormalized) AS VehicleKey,
               ROW_NUMBER() OVER (PARTITION BY ISNULL(v.RegistrationNormalized, t.VehicleNumberNormalized) ORDER BY t.DeviceCaptureTimeUtc) AS rnFirst
        FROM dbo.AppFuelTransaction AS t
        LEFT JOIN dbo.AppVehicleMaster AS v ON v.VehicleID = t.VehicleID
        JOIN dbo.AppEmployee AS e ON e.EmployeeID = t.EmployeeID
        WHERE t.TransactionDateLocal BETWEEN @FromLocal AND @ToLocal
          AND t.VerificationStatus <> 4
          AND (@VehicleID IS NULL OR t.VehicleID = @VehicleID)
          AND (@DepartmentID IS NULL OR e.DepartmentID = @DepartmentID)
    ),
    g AS
    (
        SELECT f.VehicleKey, MAX(f.VehicleID) AS VehicleID, MAX(f.FuelType) AS TxFuelType, COUNT(*) AS Transactions, COUNT(DISTINCT f.EmployeeID) AS Employees,
               SUM(f.Quantity) AS TotalQuantity, SUM(f.Amount) AS TotalAmount,
               CAST(SUM(f.Amount) / NULLIF(SUM(f.Quantity), 0) AS DECIMAL(9,2)) AS AvgRate,
               MIN(f.OdometerKm) AS MinOdometerKm, MAX(f.OdometerKm) AS MaxOdometerKm,
               SUM(CASE WHEN f.rnFirst > 1 THEN f.Quantity ELSE 0 END) AS QuantityAfterFirstFill,
               CAST(AVG(f.EfficiencyKmPerUnit) AS DECIMAL(9,2)) AS AvgReportedEfficiency,
               SUM(CASE WHEN f.VerificationStatus = 3 THEN 1 ELSE 0 END) AS FlaggedCount,
               SUM(CASE WHEN f.VerificationStatus IN (0, 1) THEN 1 ELSE 0 END) AS PendingCount,
               MAX(f.RiskLevel) AS MaxRiskLevel, MIN(f.DeviceCaptureTimeUtc) AS FirstFillUtc, MAX(f.DeviceCaptureTimeUtc) AS LastFillUtc
        FROM f
        GROUP BY f.VehicleKey
    )
    SELECT g.VehicleID, ISNULL(v.RegistrationNumber, g.VehicleKey) AS RegistrationNumber, v.MakeModel, ISNULL(v.FuelType, g.TxFuelType) AS FuelType,
           v.TankCapacity, v.ExpectedEfficiency, g.Transactions, g.Employees, g.TotalQuantity, g.TotalAmount, g.AvgRate,
           g.MinOdometerKm, g.MaxOdometerKm, g.MaxOdometerKm - g.MinOdometerKm AS OdometerDistanceKm,
           CAST((g.MaxOdometerKm - g.MinOdometerKm) / NULLIF(g.QuantityAfterFirstFill, 0) AS DECIMAL(9,2)) AS ComputedEfficiencyKmPerUnit,
           g.AvgReportedEfficiency, g.FlaggedCount, g.PendingCount, g.MaxRiskLevel, g.FirstFillUtc, g.LastFillUtc,
           (SELECT COUNT(*) FROM dbo.AppFuelTransaction AS r
             WHERE r.VerificationStatus = 4 AND r.TransactionDateLocal BETWEEN @FromLocal AND @ToLocal
               AND (r.VehicleID = g.VehicleID OR (g.VehicleID IS NULL AND r.VehicleNumberNormalized = g.VehicleKey))) AS RejectedCount
    FROM g
    LEFT JOIN dbo.AppVehicleMaster AS v ON v.VehicleID = g.VehicleID
    ORDER BY g.TotalAmount DESC;
END;
GO

IF OBJECT_ID(N'dbo.usp_Report_VisitSummary', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Report_VisitSummary;
GO
/* Visit summary per employee between two local dates (inclusive): planned assignments vs. actual visits. */
CREATE PROCEDURE dbo.usp_Report_VisitSummary
    @FromLocal    DATE,
    @ToLocal      DATE,
    @EmployeeID   INT = NULL,
    @DepartmentID INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF @ToLocal < @FromLocal THROW 50501, N'usp_Report_VisitSummary: @ToLocal must be >= @FromLocal.', 1;

    ;WITH v AS
    (
        SELECT m.EmployeeID, COUNT(*) AS TotalVisits,
               SUM(CASE WHEN m.Status = 3 THEN 1 ELSE 0 END) AS Completed,
               SUM(CASE WHEN m.Status = 2 THEN 1 ELSE 0 END) AS InProgress,
               SUM(CASE WHEN m.Status = 4 THEN 1 ELSE 0 END) AS Rescheduled,
               SUM(CASE WHEN m.Status = 5 THEN 1 ELSE 0 END) AS Cancelled,
               SUM(CASE WHEN m.Status = 6 THEN 1 ELSE 0 END) AS Missed,
               SUM(CASE WHEN m.AssignmentID IS NULL THEN 1 ELSE 0 END) AS UnplannedVisits,
               AVG(CAST(m.DurationMinutes AS DECIMAL(9,1))) AS AvgDurationMinutes,
               SUM(m.DurationMinutes) AS TotalDurationMinutes,
               SUM(CASE WHEN m.FollowUpRequired = 1 THEN 1 ELSE 0 END) AS FollowUpsRequired,
               SUM(CASE WHEN m.Outcome = 1 THEN 1 ELSE 0 END) AS SuccessfulOutcomes,
               SUM(CASE WHEN m.VerificationStatus = 3 THEN 1 ELSE 0 END) AS FlaggedVisits,
               MAX(m.RiskLevel) AS MaxRiskLevel
        FROM dbo.AppVisitMaster AS m
        WHERE m.VisitDateLocal BETWEEN @FromLocal AND @ToLocal AND (@EmployeeID IS NULL OR m.EmployeeID = @EmployeeID)
        GROUP BY m.EmployeeID
    ),
    a AS
    (
        SELECT s.AssignedEmployeeID AS EmployeeID, COUNT(*) AS PlannedAssignments,
               SUM(CASE WHEN s.Status = 3 THEN 1 ELSE 0 END) AS AssignmentsCompleted,
               SUM(CASE WHEN s.Status = 1 THEN 1 ELSE 0 END) AS AssignmentsPending,
               SUM(CASE WHEN s.Status = 6 THEN 1 ELSE 0 END) AS AssignmentsMissed
        FROM dbo.AppVisitAssignment AS s
        WHERE s.PlannedDateLocal BETWEEN @FromLocal AND @ToLocal AND (@EmployeeID IS NULL OR s.AssignedEmployeeID = @EmployeeID)
        GROUP BY s.AssignedEmployeeID
    ),
    k AS (SELECT EmployeeID FROM v UNION SELECT EmployeeID FROM a)
    SELECT e.EmployeeID, e.EmployeeCode, e.FullName, dep.DepartmentName,
           ISNULL(a.PlannedAssignments, 0) AS PlannedAssignments, ISNULL(a.AssignmentsCompleted, 0) AS AssignmentsCompleted,
           ISNULL(a.AssignmentsPending, 0) AS AssignmentsPending, ISNULL(a.AssignmentsMissed, 0) AS AssignmentsMissed,
           ISNULL(v.TotalVisits, 0) AS TotalVisits, ISNULL(v.Completed, 0) AS Completed, ISNULL(v.InProgress, 0) AS InProgress,
           ISNULL(v.Rescheduled, 0) AS Rescheduled, ISNULL(v.Cancelled, 0) AS Cancelled, ISNULL(v.Missed, 0) AS Missed,
           ISNULL(v.UnplannedVisits, 0) AS UnplannedVisits, v.AvgDurationMinutes, ISNULL(v.TotalDurationMinutes, 0) AS TotalDurationMinutes,
           ISNULL(v.FollowUpsRequired, 0) AS FollowUpsRequired, ISNULL(v.SuccessfulOutcomes, 0) AS SuccessfulOutcomes,
           ISNULL(v.FlaggedVisits, 0) AS FlaggedVisits, ISNULL(v.MaxRiskLevel, 0) AS MaxRiskLevel
    FROM k
    JOIN dbo.AppEmployee AS e ON e.EmployeeID = k.EmployeeID
    LEFT JOIN dbo.AppDepartment AS dep ON dep.DepartmentID = e.DepartmentID
    LEFT JOIN v ON v.EmployeeID = k.EmployeeID
    LEFT JOIN a ON a.EmployeeID = k.EmployeeID
    WHERE (@DepartmentID IS NULL OR e.DepartmentID = @DepartmentID)
    ORDER BY dep.DepartmentName, e.EmployeeCode;
END;
GO

IF OBJECT_ID(N'dbo.usp_Report_GpsGaps', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Report_GpsGaps;
GO
/* Gaps between consecutive Location fixes of one employee longer than @GapSeconds
   (default = GPSUpdateIntervalSeconds x GpsGapFactor, effective for the employee).
   Reason = first diagnostic event recorded inside the gap (e.g. GpsUnavailable, PermissionDenied), NULL if none. */
CREATE PROCEDURE dbo.usp_Report_GpsGaps
    @EmployeeID INT,
    @FromUtc    DATETIME2(3),
    @ToUtc      DATETIME2(3),
    @GapSeconds INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF @ToUtc <= @FromUtc THROW 50502, N'usp_Report_GpsGaps: @ToUtc must be > @FromUtc.', 1;

    IF @GapSeconds IS NULL
        SET @GapSeconds = CAST(dbo.ufn_AppSettings_GetInt('GPSUpdateIntervalSeconds', @EmployeeID, 300)
                               * dbo.ufn_AppSettings_GetDecimal('GpsGapFactor', @EmployeeID, 3) AS INT);

    ;WITH p AS
    (
        SELECT g.DeviceCaptureTimeUtc AS ToUtc, g.Latitude AS ToLatitude, g.Longitude AS ToLongitude,
               LAG(g.DeviceCaptureTimeUtc) OVER (ORDER BY g.DeviceCaptureTimeUtc) AS FromUtc,
               LAG(g.Latitude)  OVER (ORDER BY g.DeviceCaptureTimeUtc) AS FromLatitude,
               LAG(g.Longitude) OVER (ORDER BY g.DeviceCaptureTimeUtc) AS FromLongitude
        FROM dbo.AppEmployeeGPSLog AS g
        WHERE g.EmployeeID = @EmployeeID AND g.EventType = 1
          AND g.DeviceCaptureTimeUtc >= @FromUtc AND g.DeviceCaptureTimeUtc < @ToUtc
    )
    SELECT p.FromUtc, p.ToUtc, DATEDIFF(SECOND, p.FromUtc, p.ToUtc) AS GapSeconds, DATEDIFF(MINUTE, p.FromUtc, p.ToUtc) AS GapMinutes,
           p.FromLatitude, p.FromLongitude, p.ToLatitude, p.ToLongitude, diag.EventType AS DiagnosticEventType,
           CASE diag.EventType WHEN 2 THEN 'GpsUnavailable' WHEN 3 THEN 'PermissionDenied' WHEN 4 THEN 'ServiceStarted'
                               WHEN 5 THEN 'ServiceStopped' WHEN 6 THEN 'MockLocationDetected' WHEN 7 THEN 'LocationServicesOff'
                               WHEN 8 THEN 'LowBattery' END AS Reason,
           @GapSeconds AS ThresholdSeconds
    FROM p
    OUTER APPLY (SELECT TOP (1) d.EventType
                 FROM dbo.AppEmployeeGPSLog AS d
                 WHERE d.EmployeeID = @EmployeeID AND d.EventType <> 1
                   AND d.DeviceCaptureTimeUtc > p.FromUtc AND d.DeviceCaptureTimeUtc < p.ToUtc
                 ORDER BY d.DeviceCaptureTimeUtc) AS diag
    WHERE p.FromUtc IS NOT NULL AND DATEDIFF(SECOND, p.FromUtc, p.ToUtc) > @GapSeconds
    ORDER BY p.FromUtc;
END;
GO

IF OBJECT_ID(N'dbo.usp_Report_SyncHealth', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Report_SyncHealth;
GO
/* Device synchronisation health (vw_AppDeviceSyncHealth) + error count from AppSyncAudit in the last 24 h. */
CREATE PROCEDURE dbo.usp_Report_SyncHealth
    @OnlyProblems BIT = 0,
    @DepartmentID INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Since DATETIME2(3) = DATEADD(HOUR, -24, SYSUTCDATETIME());

    SELECT h.DeviceID, h.EmployeeID, h.EmployeeCode, h.FullName, h.DepartmentID, h.DeviceStatus, h.AppVersion, h.AppBuild, h.Model,
           h.LastHeartbeatUtc, h.LastSuccessfulSyncUtc, h.LastSyncError, h.LastClockSkewSeconds,
           h.PendingTransactions, h.PendingGpsPoints, h.PendingEvidence, h.LocalStorageBytes, h.MissingEvidenceOver1h,
           h.LocationPermissionGranted, h.BackgroundLocationGranted, h.LocationServicesEnabled, h.BatteryOptimizationIgnored,
           h.BatteryPercent, h.HasSyncProblem,
           ISNULL(err.Errors24h, 0) AS ApiErrors24h, err.LastErrorUtc, err.LastErrorCode
    FROM dbo.vw_AppDeviceSyncHealth AS h
    OUTER APPLY (SELECT COUNT(*) AS Errors24h, MAX(s.ServerReceivedUtc) AS LastErrorUtc,
                        (SELECT TOP (1) s2.ErrorCode FROM dbo.AppSyncAudit AS s2
                          WHERE s2.DeviceID = h.DeviceID AND s2.HttpStatus >= 400 AND s2.ServerReceivedUtc >= @Since
                          ORDER BY s2.ServerReceivedUtc DESC) AS LastErrorCode
                 FROM dbo.AppSyncAudit AS s
                 WHERE s.DeviceID = h.DeviceID AND s.HttpStatus >= 400 AND s.ServerReceivedUtc >= @Since) AS err
    WHERE (@OnlyProblems = 0 OR h.HasSyncProblem = 1)
      AND (@DepartmentID IS NULL OR h.DepartmentID = @DepartmentID)
    ORDER BY h.HasSyncProblem DESC, h.LastSuccessfulSyncUtc;
END;
GO

IF OBJECT_ID(N'dbo.usp_Dashboard_Kpis', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Dashboard_Kpis;
GO
/* Dashboard KPI set for @DateLocal (one row). GPS freshness for on-duty employees uses each employee's effective
   GPSUpdateIntervalSeconds x StaleLocationFactor: age <= threshold → fresh, older → stale, no fix → NoGps. */
CREATE PROCEDURE dbo.usp_Dashboard_Kpis
    @DateLocal    DATE,
    @DepartmentID INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();

    CREATE TABLE #E (EmployeeID INT NOT NULL PRIMARY KEY, IsFieldEmployee BIT NOT NULL);
    INSERT #E (EmployeeID, IsFieldEmployee)
    SELECT EmployeeID, IsFieldEmployee FROM dbo.AppEmployee
    WHERE IsActive = 1 AND (@DepartmentID IS NULL OR DepartmentID = @DepartmentID);

    DECLARE @Active INT, @Field INT, @OnDuty INT, @Present INT, @MissingField INT, @Fresh INT, @Stale INT, @NoGps INT,
            @VisitsCompleted INT, @VisitsInProgress INT, @VisitsPending INT, @VisitsMissed INT,
            @FuelCount INT, @FuelAmount DECIMAL(14,2), @FuelQty DECIMAL(12,3),
            @PendingVerification INT, @FlaggedForReview INT, @SuspiciousToday INT,
            @OpenAlerts INT, @CriticalAlerts INT, @SyncProblems INT, @PendingDevices INT, @MissingEvidence INT;

    SELECT @Active = COUNT(*), @Field = SUM(CASE WHEN IsFieldEmployee = 1 THEN 1 ELSE 0 END) FROM #E;

    SELECT @OnDuty = COUNT(DISTINCT s.EmployeeID)
    FROM dbo.AppDutySession AS s JOIN #E AS e ON e.EmployeeID = s.EmployeeID WHERE s.Status = 1;

    SELECT @Present = COUNT(DISTINCT a.EmployeeID)
    FROM dbo.AppAttendance AS a JOIN #E AS e ON e.EmployeeID = a.EmployeeID
    WHERE a.AttendanceDateLocal = @DateLocal AND a.AttendanceType = 1 AND a.VerificationStatus <> 4;

    SELECT @MissingField = COUNT(*)
    FROM #E AS e
    WHERE e.IsFieldEmployee = 1
      AND NOT EXISTS (SELECT 1 FROM dbo.AppAttendance AS a WHERE a.EmployeeID = e.EmployeeID AND a.AttendanceDateLocal = @DateLocal
                         AND a.AttendanceType = 1 AND a.VerificationStatus <> 4);

    SELECT @Fresh = SUM(CASE WHEN x.AgeSeconds IS NOT NULL AND x.AgeSeconds <= x.Threshold THEN 1 ELSE 0 END),
           @Stale = SUM(CASE WHEN x.AgeSeconds > x.Threshold THEN 1 ELSE 0 END),
           @NoGps = SUM(CASE WHEN x.AgeSeconds IS NULL THEN 1 ELSE 0 END)
    FROM (SELECT DISTINCT s.EmployeeID FROM dbo.AppDutySession AS s JOIN #E AS e ON e.EmployeeID = s.EmployeeID WHERE s.Status = 1) AS d
    LEFT JOIN dbo.AppEmployeeLastLocation AS ll ON ll.EmployeeID = d.EmployeeID
    CROSS APPLY (SELECT DATEDIFF(SECOND, ll.DeviceCaptureTimeUtc, @Now) AS AgeSeconds,
                        dbo.ufn_AppSettings_GetInt('GPSUpdateIntervalSeconds', d.EmployeeID, 300)
                          * dbo.ufn_AppSettings_GetDecimal('StaleLocationFactor', d.EmployeeID, 2) AS Threshold) AS x;

    SELECT @VisitsCompleted  = SUM(CASE WHEN v.Status = 3 THEN 1 ELSE 0 END),
           @VisitsInProgress = SUM(CASE WHEN v.Status = 2 THEN 1 ELSE 0 END)
    FROM dbo.AppVisitMaster AS v JOIN #E AS e ON e.EmployeeID = v.EmployeeID
    WHERE v.VisitDateLocal = @DateLocal;

    SELECT @VisitsPending = SUM(CASE WHEN s.Status = 1 THEN 1 ELSE 0 END),
           @VisitsMissed  = SUM(CASE WHEN s.Status = 6 THEN 1 ELSE 0 END)
    FROM dbo.AppVisitAssignment AS s JOIN #E AS e ON e.EmployeeID = s.AssignedEmployeeID
    WHERE s.PlannedDateLocal = @DateLocal;

    SELECT @FuelCount = COUNT(*), @FuelAmount = SUM(f.Amount), @FuelQty = SUM(f.Quantity)
    FROM dbo.AppFuelTransaction AS f JOIN #E AS e ON e.EmployeeID = f.EmployeeID
    WHERE f.TransactionDateLocal = @DateLocal AND f.VerificationStatus <> 4;

    SELECT @PendingVerification =
              (SELECT COUNT(*) FROM dbo.AppAttendance AS a JOIN #E AS e ON e.EmployeeID = a.EmployeeID WHERE a.VerificationStatus IN (0, 1))
            + (SELECT COUNT(*) FROM dbo.AppVisitMaster AS v JOIN #E AS e ON e.EmployeeID = v.EmployeeID WHERE v.VerificationStatus IN (0, 1))
            + (SELECT COUNT(*) FROM dbo.AppFuelTransaction AS f JOIN #E AS e ON e.EmployeeID = f.EmployeeID WHERE f.VerificationStatus IN (0, 1)),
           @FlaggedForReview =
              (SELECT COUNT(*) FROM dbo.AppAttendance AS a JOIN #E AS e ON e.EmployeeID = a.EmployeeID WHERE a.VerificationStatus = 3)
            + (SELECT COUNT(*) FROM dbo.AppVisitMaster AS v JOIN #E AS e ON e.EmployeeID = v.EmployeeID WHERE v.VerificationStatus = 3)
            + (SELECT COUNT(*) FROM dbo.AppFuelTransaction AS f JOIN #E AS e ON e.EmployeeID = f.EmployeeID WHERE f.VerificationStatus = 3),
           @SuspiciousToday =
              (SELECT COUNT(*) FROM dbo.AppAttendance AS a JOIN #E AS e ON e.EmployeeID = a.EmployeeID
                WHERE a.AttendanceDateLocal = @DateLocal AND (a.VerificationStatus = 3 OR a.RiskLevel >= 3))
            + (SELECT COUNT(*) FROM dbo.AppVisitMaster AS v JOIN #E AS e ON e.EmployeeID = v.EmployeeID
                WHERE v.VisitDateLocal = @DateLocal AND (v.VerificationStatus = 3 OR v.RiskLevel >= 3))
            + (SELECT COUNT(*) FROM dbo.AppFuelTransaction AS f JOIN #E AS e ON e.EmployeeID = f.EmployeeID
                WHERE f.TransactionDateLocal = @DateLocal AND (f.VerificationStatus = 3 OR f.RiskLevel >= 3));

    SELECT @OpenAlerts = COUNT(*), @CriticalAlerts = SUM(CASE WHEN a.Severity >= 3 THEN 1 ELSE 0 END)
    FROM dbo.AppAlert AS a
    WHERE a.Status IN (1, 2)
      AND (@DepartmentID IS NULL OR a.DepartmentID = @DepartmentID OR a.EmployeeID IN (SELECT EmployeeID FROM #E));

    SELECT @SyncProblems = COUNT(*) FROM dbo.vw_AppDeviceSyncHealth AS h JOIN #E AS e ON e.EmployeeID = h.EmployeeID WHERE h.HasSyncProblem = 1;
    SELECT @PendingDevices = COUNT(*) FROM dbo.AppDeviceRegistration AS d JOIN #E AS e ON e.EmployeeID = d.EmployeeID WHERE d.Status = 0;
    SELECT @MissingEvidence = COUNT(*) FROM dbo.AppEvidence AS ev JOIN #E AS e ON e.EmployeeID = ev.EmployeeID
    WHERE ev.ReceivedUtc IS NULL AND ev.DeclaredUtc < DATEADD(HOUR, -1, @Now);

    SELECT @DateLocal AS DateLocal, @Now AS GeneratedUtc,
           ISNULL(@Active, 0) AS ActiveEmployees, ISNULL(@Field, 0) AS FieldEmployees,
           ISNULL(@OnDuty, 0) AS EmployeesOnDuty,
           ISNULL(@Present, 0) AS AttendancePresentToday, ISNULL(@MissingField, 0) AS AttendanceMissingToday,
           ISNULL(@Fresh, 0) AS GpsFreshCount, ISNULL(@Stale, 0) AS GpsStaleCount, ISNULL(@NoGps, 0) AS GpsNoFixCount,
           ISNULL(@VisitsCompleted, 0) AS VisitsCompletedToday, ISNULL(@VisitsInProgress, 0) AS VisitsInProgressToday,
           ISNULL(@VisitsPending, 0) AS VisitsPendingToday, ISNULL(@VisitsMissed, 0) AS VisitsMissedToday,
           ISNULL(@FuelCount, 0) AS FuelTransactionsToday, ISNULL(@FuelAmount, 0) AS FuelCostToday, ISNULL(@FuelQty, 0) AS FuelQuantityToday,
           ISNULL(@PendingVerification, 0) AS PendingVerification, ISNULL(@FlaggedForReview, 0) AS FlaggedForReview,
           ISNULL(@SuspiciousToday, 0) AS SuspiciousEntriesToday,
           ISNULL(@OpenAlerts, 0) AS OpenAlerts, ISNULL(@CriticalAlerts, 0) AS HighOrCriticalOpenAlerts,
           ISNULL(@SyncProblems, 0) AS DevicesWithSyncProblems, ISNULL(@PendingDevices, 0) AS DevicesPendingApproval,
           ISNULL(@MissingEvidence, 0) AS EvidenceMissingOver1h;
END;
GO
