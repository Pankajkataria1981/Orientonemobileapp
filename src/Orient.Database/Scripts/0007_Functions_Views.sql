-- orient:reapply-on-change
-- =====================================================================================================
-- 0007_Functions_Views.sql  —  Helper functions, spec-named compatibility views, operational views.
-- Re-applied (drop + create) when the file changes.
-- =====================================================================================================

-- Effective setting value for an employee: Employee override -> Department override -> Global
-- (same precedence as Orient.Infrastructure.Core.SqlSettingsProvider). @EmployeeID NULL = Global only.
-- Procedures/views/filtered indexes require these; set explicitly so the script is safe in sqlcmd/SSMS too.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.ufn_AppSettings_GetEffective', N'FN') IS NOT NULL DROP FUNCTION dbo.ufn_AppSettings_GetEffective;
GO
CREATE FUNCTION dbo.ufn_AppSettings_GetEffective (@SettingKey VARCHAR(100), @EmployeeID INT)
RETURNS NVARCHAR(1000)
AS
BEGIN
    DECLARE @Value NVARCHAR(1000), @DepartmentID INT;
    IF @EmployeeID IS NOT NULL
        SELECT @DepartmentID = DepartmentID FROM dbo.AppEmployee WHERE EmployeeID = @EmployeeID;

    SELECT TOP (1) @Value = s.SettingValue
    FROM dbo.AppSettings AS s
    WHERE s.SettingKey = @SettingKey
      AND (   s.ScopeType = 'Global'
           OR (s.ScopeType = 'Department' AND s.ScopeID = @DepartmentID)
           OR (s.ScopeType = 'Employee'   AND s.ScopeID = @EmployeeID))
    ORDER BY CASE s.ScopeType WHEN 'Employee' THEN 1 WHEN 'Department' THEN 2 ELSE 3 END;

    RETURN @Value;
END;
GO

IF OBJECT_ID(N'dbo.ufn_AppSettings_GetInt', N'FN') IS NOT NULL DROP FUNCTION dbo.ufn_AppSettings_GetInt;
GO
CREATE FUNCTION dbo.ufn_AppSettings_GetInt (@SettingKey VARCHAR(100), @EmployeeID INT, @Fallback INT)
RETURNS INT
AS
BEGIN
    RETURN ISNULL(TRY_CONVERT(INT, dbo.ufn_AppSettings_GetEffective(@SettingKey, @EmployeeID)), @Fallback);
END;
GO

IF OBJECT_ID(N'dbo.ufn_AppSettings_GetDecimal', N'FN') IS NOT NULL DROP FUNCTION dbo.ufn_AppSettings_GetDecimal;
GO
CREATE FUNCTION dbo.ufn_AppSettings_GetDecimal (@SettingKey VARCHAR(100), @EmployeeID INT, @Fallback DECIMAL(18,4))
RETURNS DECIMAL(18,4)
AS
BEGIN
    RETURN ISNULL(TRY_CONVERT(DECIMAL(18,4), dbo.ufn_AppSettings_GetEffective(@SettingKey, @EmployeeID)), @Fallback);
END;
GO

IF OBJECT_ID(N'dbo.vw_AppAttendanceEvidence', N'V') IS NOT NULL DROP VIEW dbo.vw_AppAttendanceEvidence;
GO
CREATE VIEW dbo.vw_AppAttendanceEvidence
AS
SELECT e.EvidenceID, e.OwnerID AS AttendanceID, a.EmployeeID, a.AttendanceDateLocal, a.AttendanceType,
       e.Kind, e.DeclaredSha256, e.StoredSha256, e.DeclaredSizeBytes, e.StoredSizeBytes, e.ContentType,
       e.CapturedUtc, e.DeclaredUtc, e.ReceivedUtc, e.StoragePath, e.SharpnessScore, e.BrightnessScore,
       e.FacesDetected, e.ServerFacesDetected, e.LivenessPassed, e.PerceptualHash, e.DuplicateOfEvidenceID, e.RetentionStatus
FROM dbo.AppEvidence AS e
JOIN dbo.AppAttendance AS a ON a.AttendanceID = e.OwnerID
WHERE e.OwnerType = 1;
GO

IF OBJECT_ID(N'dbo.vw_AppVisitEvidence', N'V') IS NOT NULL DROP VIEW dbo.vw_AppVisitEvidence;
GO
CREATE VIEW dbo.vw_AppVisitEvidence
AS
SELECT e.EvidenceID, e.OwnerID AS VisitID, v.EmployeeID, v.VisitDateLocal, v.PartyName,
       e.Kind, e.DeclaredSha256, e.StoredSha256, e.DeclaredSizeBytes, e.StoredSizeBytes, e.ContentType,
       e.CapturedUtc, e.DeclaredUtc, e.ReceivedUtc, e.StoragePath, e.SharpnessScore, e.BrightnessScore,
       e.FacesDetected, e.ServerFacesDetected, e.LivenessPassed, e.PerceptualHash, e.DuplicateOfEvidenceID, e.RetentionStatus
FROM dbo.AppEvidence AS e
JOIN dbo.AppVisitMaster AS v ON v.VisitID = e.OwnerID
WHERE e.OwnerType = 3;
GO

IF OBJECT_ID(N'dbo.vw_AppFuelEvidence', N'V') IS NOT NULL DROP VIEW dbo.vw_AppFuelEvidence;
GO
CREATE VIEW dbo.vw_AppFuelEvidence
AS
SELECT e.EvidenceID, e.OwnerID AS FuelTransactionID, f.EmployeeID, f.VehicleID, f.TransactionDateLocal, f.BillNumberNormalized,
       e.Kind, e.DeclaredSha256, e.StoredSha256, e.DeclaredSizeBytes, e.StoredSizeBytes, e.ContentType,
       e.CapturedUtc, e.DeclaredUtc, e.ReceivedUtc, e.StoragePath, e.SharpnessScore, e.BrightnessScore,
       e.FacesDetected, e.ServerFacesDetected, e.LivenessPassed, e.PerceptualHash, e.DuplicateOfEvidenceID, e.RetentionStatus
FROM dbo.AppEvidence AS e
JOIN dbo.AppFuelTransaction AS f ON f.FuelTransactionID = e.OwnerID
WHERE e.OwnerType = 4;
GO

IF OBJECT_ID(N'dbo.vw_AppAttendanceVerification', N'V') IS NOT NULL DROP VIEW dbo.vw_AppAttendanceVerification;
GO
CREATE VIEW dbo.vw_AppAttendanceVerification
AS
SELECT r.VerificationResultID, r.OwnerID AS AttendanceID, a.EmployeeID, a.AttendanceDateLocal,
       r.RuleCode, r.Passed, r.ScoreContribution, r.Details, r.Source, r.RuleVersion, r.EvaluatedUtc, r.EvaluatedByEmployeeID
FROM dbo.AppVerificationResult AS r
JOIN dbo.AppAttendance AS a ON a.AttendanceID = r.OwnerID
WHERE r.OwnerType = 1;
GO

-- Spec name AppTrackingSession = AppDutySession
IF OBJECT_ID(N'dbo.vw_AppTrackingSession', N'V') IS NOT NULL DROP VIEW dbo.vw_AppTrackingSession;
GO
CREATE VIEW dbo.vw_AppTrackingSession
AS
SELECT d.DutySessionID AS TrackingSessionID, d.DutySessionID, d.EmployeeID, d.DeviceID, d.Status, d.StartDateLocal,
       d.DeviceStartTimeUtc AS StartTimeUtc, d.DeviceEndTimeUtc AS EndTimeUtc, d.EndReason, d.TrackingIntervalSeconds,
       d.SettingsVersion, d.PointsReceived, d.FirstPointUtc, d.LastPointUtc, d.LastPointReceivedUtc, d.GpsDistanceKm,
       d.StartLatitude, d.StartLongitude, d.EndLatitude, d.EndLongitude, d.VerificationStatus, d.RiskLevel
FROM dbo.AppDutySession AS d;
GO

-- Spec name AppTrackingAlert = tracking-type rows of AppAlert
-- (1 GpsNotUpdating, 2 DeviceOfflineTooLong, 3 LowBattery, 4 GpsPermissionDisabled, 13 SyncBacklog, 15 MockLocation)
IF OBJECT_ID(N'dbo.vw_AppTrackingAlert', N'V') IS NOT NULL DROP VIEW dbo.vw_AppTrackingAlert;
GO
CREATE VIEW dbo.vw_AppTrackingAlert
AS
SELECT a.AlertID AS TrackingAlertID, a.AlertID, a.AlertType, a.Severity, a.Status, a.DedupKey, a.Title, a.Message,
       a.EmployeeID, a.DeviceID, a.DepartmentID, a.ReferenceID AS DutySessionID, a.Latitude, a.Longitude,
       a.FirstSeenUtc, a.LastSeenUtc, a.OccurrenceCount, a.AcknowledgedByEmployeeID, a.AcknowledgedUtc,
       a.ResolvedByEmployeeID, a.ResolvedUtc, a.ResolutionRemarks
FROM dbo.AppAlert AS a
WHERE a.AlertType IN (1, 2, 3, 4, 13, 15);
GO

-- Live map source: one row per active employee with last location + active duty session.
-- Status (LiveTrackingStatus) is computed by the API from AgeSeconds and settings.
IF OBJECT_ID(N'dbo.vw_AppLiveLocation', N'V') IS NOT NULL DROP VIEW dbo.vw_AppLiveLocation;
GO
CREATE VIEW dbo.vw_AppLiveLocation
AS
SELECT e.EmployeeID, e.EmployeeCode, e.FullName, e.FullNameHindi, e.DepartmentID, dep.DepartmentName, e.ManagerEmployeeID,
       ds.DutySessionID, CAST(CASE WHEN ds.DutySessionID IS NULL THEN 0 ELSE 1 END AS BIT) AS OnDuty, ds.TrackingIntervalSeconds,
       ll.Latitude, ll.Longitude, ll.AccuracyMeters, ll.Speed, ll.Heading, ll.DeviceCaptureTimeUtc AS LastFixUtc,
       ll.LastServerContactUtc, ll.BatteryLevel, ll.ChargingStatus, ll.MockLocationSignal, ll.LastEventType, ll.LastEventUtc,
       DATEDIFF(SECOND, ll.DeviceCaptureTimeUtc, SYSUTCDATETIME()) AS AgeSeconds
FROM dbo.AppEmployee AS e
LEFT JOIN dbo.AppDepartment AS dep ON dep.DepartmentID = e.DepartmentID
LEFT JOIN dbo.AppEmployeeLastLocation AS ll ON ll.EmployeeID = e.EmployeeID
OUTER APPLY (SELECT TOP (1) d.DutySessionID, d.TrackingIntervalSeconds
             FROM dbo.AppDutySession AS d
             WHERE d.EmployeeID = e.EmployeeID AND d.Status = 1
             ORDER BY d.DeviceStartTimeUtc DESC) AS ds
WHERE e.IsActive = 1;
GO

-- Per-device sync health (used by usp_Report_SyncHealth and usp_Dashboard_Kpis).
-- HasSyncProblem = approved device AND (unsynced data older than OfflineAfterMinutes, OR GPS backlog > 5 batches,
--                  OR last reported sync error newer than last success, OR heartbeat older than OfflineAfterMinutes during duty).
IF OBJECT_ID(N'dbo.vw_AppDeviceSyncHealth', N'V') IS NOT NULL DROP VIEW dbo.vw_AppDeviceSyncHealth;
GO
CREATE VIEW dbo.vw_AppDeviceSyncHealth
AS
SELECT d.DeviceID, d.EmployeeID, e.EmployeeCode, e.FullName, e.DepartmentID, d.Status AS DeviceStatus, d.AppVersion, d.AppBuild,
       d.Model, d.LastHeartbeatUtc, d.LastSuccessfulSyncUtc, d.LastSyncError, d.LastClockSkewSeconds,
       d.PendingTransactions, d.PendingGpsPoints, d.PendingEvidence, d.LocalStorageBytes,
       d.LocationPermissionGranted, d.BackgroundLocationGranted, d.LocationServicesEnabled, d.BatteryOptimizationIgnored,
       d.BatteryPercent, cfg.OfflineAfterMinutes, ISNULL(me.MissingEvidenceCount, 0) AS MissingEvidenceOver1h,
       CAST(CASE WHEN d.Status = 1 AND (
                     (ISNULL(d.PendingTransactions, 0) + ISNULL(d.PendingEvidence, 0) > 0
                        AND (d.LastSuccessfulSyncUtc IS NULL OR d.LastSuccessfulSyncUtc < DATEADD(MINUTE, -cfg.OfflineAfterMinutes, SYSUTCDATETIME())))
                  OR ISNULL(d.PendingGpsPoints, 0) > cfg.GpsBatchSize * 5
                  OR (d.LastSyncError IS NOT NULL AND d.LastHeartbeatUtc IS NOT NULL
                        AND (d.LastSuccessfulSyncUtc IS NULL OR d.LastSuccessfulSyncUtc < d.LastHeartbeatUtc))
                  OR (onduty.IsOnDuty = 1 AND (d.LastHeartbeatUtc IS NULL OR d.LastHeartbeatUtc < DATEADD(MINUTE, -cfg.OfflineAfterMinutes, SYSUTCDATETIME())))
                  OR ISNULL(me.MissingEvidenceCount, 0) > 0)
            THEN 1 ELSE 0 END AS BIT) AS HasSyncProblem
FROM dbo.AppDeviceRegistration AS d
JOIN dbo.AppEmployee AS e ON e.EmployeeID = d.EmployeeID
CROSS APPLY (SELECT dbo.ufn_AppSettings_GetInt('OfflineAfterMinutes', d.EmployeeID, 60) AS OfflineAfterMinutes,
                    dbo.ufn_AppSettings_GetInt('GpsBatchSize', d.EmployeeID, 200) AS GpsBatchSize) AS cfg
OUTER APPLY (SELECT TOP (1) CAST(1 AS BIT) AS IsOnDuty FROM dbo.AppDutySession AS s
             WHERE s.EmployeeID = d.EmployeeID AND s.DeviceID = d.DeviceID AND s.Status = 1) AS onduty
OUTER APPLY (SELECT COUNT(*) AS MissingEvidenceCount FROM dbo.AppEvidence AS ev
             WHERE ev.ReceivedUtc IS NULL AND ev.EmployeeID = d.EmployeeID
               AND ev.DeclaredUtc < DATEADD(HOUR, -1, SYSUTCDATETIME())) AS me
WHERE e.IsActive = 1;
GO
