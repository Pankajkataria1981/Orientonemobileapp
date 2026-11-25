-- Smoke test used for docs/DATABASE_TEST_RESULTS.md. NOT part of the migrations.
-- All functional test data is created inside a transaction that is ROLLED BACK (sections A-B);
-- sections C-D write a few audit/retention-run rows, so run it only against a throw-away verification database.
-- Run: sqlcmd -S "(localdb)\MSSQLLocalDB" -d OrientFieldForce_Verify -E -b -I -f 65001 -W -s "|" -i Smoke.sql
SET NOCOUNT ON;
PRINT '=== A. Settings validation (expected failures, no data written) ===';
BEGIN TRY EXEC dbo.usp_AppSettings_Set @SettingKey = 'GPSUpdateIntervalSeconds', @SettingValue = N'5'; PRINT 'FAIL: min not enforced'; END TRY
BEGIN CATCH PRINT 'OK expected error ' + CAST(ERROR_NUMBER() AS VARCHAR(10)) + ': ' + ERROR_MESSAGE(); END CATCH;
GO
BEGIN TRY EXEC dbo.usp_AppSettings_Set @SettingKey = 'TransactionRetentionDays', @SettingValue = N'100'; PRINT 'FAIL: 365 floor not enforced'; END TRY
BEGIN CATCH PRINT 'OK expected error ' + CAST(ERROR_NUMBER() AS VARCHAR(10)) + ': ' + ERROR_MESSAGE(); END CATCH;
GO
BEGIN TRY EXEC dbo.usp_AppSettings_Set @SettingKey = 'NoSuchKey', @SettingValue = N'1'; PRINT 'FAIL'; END TRY
BEGIN CATCH PRINT 'OK expected error ' + CAST(ERROR_NUMBER() AS VARCHAR(10)) + ': ' + ERROR_MESSAGE(); END CATCH;
GO
BEGIN TRY EXEC dbo.usp_AppSettings_Set @SettingKey = 'TrackingDutyStartLocal', @SettingValue = N'8am'; PRINT 'FAIL'; END TRY
BEGIN CATCH PRINT 'OK expected error ' + CAST(ERROR_NUMBER() AS VARCHAR(10)) + ': ' + ERROR_MESSAGE(); END CATCH;
GO
DECLARE @E dbo.GpsPointTableType, @r UNIQUEIDENTIFIER = NEWID(), @b UNIQUEIDENTIFIER = NEWID();
BEGIN TRY EXEC dbo.usp_AppEmployeeGPSLog_InsertBatch @EmployeeID = 1, @DeviceID = @r, @BatchID = @b, @Points = @E; PRINT 'FAIL'; END TRY
BEGIN CATCH PRINT 'OK expected error ' + CAST(ERROR_NUMBER() AS VARCHAR(10)) + ': ' + ERROR_MESSAGE(); END CATCH;
GO

PRINT '=== B. Functional tests inside a transaction that is ROLLED BACK ===';
SET XACT_ABORT ON;
BEGIN TRANSACTION;

DECLARE @Dept INT = (SELECT DepartmentID FROM dbo.AppDepartment WHERE DepartmentCode = N'HO');
INSERT dbo.AppEmployee (EmployeeCode, FullName, DepartmentID) VALUES (N'SMOKE001', N'Smoke Test Employee', @Dept);
DECLARE @Emp INT = SCOPE_IDENTITY();
INSERT dbo.AppUserCredential (EmployeeID, PasswordHash) VALUES (@Emp, '$argon2id$v=19$m=65536,t=3,p=2$c21va2U=$c21va2U=');
DECLARE @Dev UNIQUEIDENTIFIER = NEWID();
INSERT dbo.AppDeviceRegistration (DeviceID, EmployeeID, Status) VALUES (@Dev, @Emp, 1);
DECLARE @Duty UNIQUEIDENTIFIER = NEWID();
INSERT dbo.AppDutySession (DutySessionID, EmployeeID, DeviceID, StartDateLocal, TrackingIntervalSeconds, DeviceStartTimeUtc)
VALUES (@Duty, @Emp, @Dev, CAST(SYSUTCDATETIME() AS DATE), 300, DATEADD(MINUTE, -60, SYSUTCDATETIME()));

-- ---- GPS batch
DECLARE @t0 DATETIME2(3) = DATEADD(MINUTE, -30, SYSUTCDATETIME());
DECLARE @g1 UNIQUEIDENTIFIER = NEWID(), @g2 UNIQUEIDENTIFIER = NEWID(), @g3 UNIQUEIDENTIFIER = NEWID(), @g4 UNIQUEIDENTIFIER = NEWID(), @bad UNIQUEIDENTIFIER = NEWID();
DECLARE @P dbo.GpsPointTableType;
INSERT @P (GPSEventID, DutySessionID, EventType, Latitude, Longitude, AccuracyMeters, SpeedMps, HeadingDegrees, AltitudeMeters,
           DeviceCaptureTimeUtc, FixTimeUtc, BatteryPercent, IsCharging, Provider, MockLocationSignal, TrackingSettingsVersion)
VALUES (@g1, @Duty, 1, 26.912434, 75.787270, 8.5, 1.2, 90, 431, @t0,                      @t0, 80, 0, 'fused', 0, 1),
       (@g2, @Duty, 1, 26.913000, 75.788000, 9.0, 1.5, 95, 431, DATEADD(MINUTE, 5, @t0),  DATEADD(MINUTE, 5, @t0), 79, 0, 'gps', 0, 1),
       (@g3, @Duty, 1, 26.914000, 75.789000, 7.0, 0.0, NULL, NULL, DATEADD(MINUTE, 25, @t0), DATEADD(MINUTE, 25, @t0), 78, 0, 'gps', 0, 1),
       (@g4, @Duty, 2, NULL, NULL, NULL, NULL, NULL, NULL, DATEADD(MINUTE, 15, @t0), NULL, 78, 0, NULL, 0, 1),     -- diagnostic, no coordinates
       (@g2, @Duty, 1, 26.913000, 75.788000, 9.0, 1.5, 95, 431, DATEADD(MINUTE, 5, @t0),  DATEADD(MINUTE, 5, @t0), 79, 0, 'gps', 0, 1), -- in-batch duplicate
       (@bad, @Duty, 1, 126.0, 75.0, 5, NULL, NULL, NULL, DATEADD(MINUTE, 6, @t0), NULL, 70, 0, 'gps', 0, 1);        -- invalid latitude
DECLARE @Batch UNIQUEIDENTIFIER = NEWID();

PRINT '--- GPS call 1 (expect Received 6, Inserted 4, Duplicates 1, Rejected 1)';
EXEC dbo.usp_AppEmployeeGPSLog_InsertBatch @EmployeeID = @Emp, @DeviceID = @Dev, @BatchID = @Batch, @DeviceClockUtc = NULL, @Points = @P;
PRINT '--- GPS call 2, same batch & points (expect Inserted 0, Duplicates 5, Rejected 1, same 4 accepted ids)';
EXEC dbo.usp_AppEmployeeGPSLog_InsertBatch @EmployeeID = @Emp, @DeviceID = @Dev, @BatchID = @Batch, @DeviceClockUtc = NULL, @Points = @P;
SELECT 'GpsRowsForEmployee' AS [Check], COUNT(*) AS Value FROM dbo.AppEmployeeGPSLog WHERE EmployeeID = @Emp;
SELECT 'BatchRow' AS [Check], PointsReceived, PointsInserted, PointsDuplicate, PointsRejected, RepeatCount FROM dbo.AppGPSUploadBatch WHERE BatchID = @Batch;

PRINT '--- Late OLD point (capture t0-20min) must NOT overwrite last location';
DECLARE @P2 dbo.GpsPointTableType;
INSERT @P2 (GPSEventID, DutySessionID, EventType, Latitude, Longitude, AccuracyMeters, DeviceCaptureTimeUtc, MockLocationSignal, TrackingSettingsVersion)
VALUES (NEWID(), @Duty, 1, 26.900000, 75.700000, 10, DATEADD(MINUTE, -20, @t0), 0, 1);
DECLARE @Batch2 UNIQUEIDENTIFIER = NEWID();
EXEC dbo.usp_AppEmployeeGPSLog_InsertBatch @EmployeeID = @Emp, @DeviceID = @Dev, @BatchID = @Batch2, @DeviceClockUtc = NULL, @Points = @P2;
SELECT 'LastLocation' AS [Check], CASE WHEN GPSEventID = @g3 THEN 'OK newest point kept' ELSE 'FAIL' END AS Result,
       Latitude, Longitude, DeviceCaptureTimeUtc, LastEventType, LastEventUtc FROM dbo.AppEmployeeLastLocation WHERE EmployeeID = @Emp;
SELECT 'DutySession' AS [Check], PointsReceived, FirstPointUtc, LastPointUtc FROM dbo.AppDutySession WHERE DutySessionID = @Duty;

PRINT '--- GPS gaps report (threshold 600 s; gap 5->25 min = 1200 s with GpsUnavailable diagnostic inside)';
DECLARE @from DATETIME2(3) = DATEADD(MINUTE, -60, @t0), @to DATETIME2(3) = DATEADD(MINUTE, 60, @t0);
EXEC dbo.usp_Report_GpsGaps @EmployeeID = @Emp, @FromUtc = @from, @ToUtc = @to, @GapSeconds = 600;

-- ---- Alerts (dedup)
PRINT '--- Alert raise twice (expect IsNew 1 then 0 / OccurrenceCount 2)';
EXEC dbo.usp_AppAlert_Raise @AlertType = 1, @Severity = 2, @DedupKey = N'GpsNotUpdating:emp:smoke', @Title = N'GPS not updating', @EmployeeID = @Emp;
EXEC dbo.usp_AppAlert_Raise @AlertType = 1, @Severity = 3, @DedupKey = N'GpsNotUpdating:emp:smoke', @Title = N'GPS not updating', @EmployeeID = @Emp;
SELECT 'TrackingAlertView' AS [Check], TrackingAlertID, Severity, OccurrenceCount, Status FROM dbo.vw_AppTrackingAlert WHERE EmployeeID = @Emp;

-- ---- Timeline (idempotent on reference)
PRINT '--- Timeline add twice with same reference (expect IsNew 1 then 0)';
DECLARE @today DATE = CAST(SYSUTCDATETIME() AS DATE), @nowx DATETIME2(3) = SYSUTCDATETIME();
EXEC dbo.usp_AppActivityTimeline_Add @EmployeeID = @Emp, @ActivityType = 4, @OccurredUtc = @nowx, @ActivityDateLocal = @today, @Summary = N'Duty started', @ReferenceType = 2, @ReferenceID = @Duty;
EXEC dbo.usp_AppActivityTimeline_Add @EmployeeID = @Emp, @ActivityType = 4, @OccurredUtc = @nowx, @ActivityDateLocal = @today, @Summary = N'Duty started', @ReferenceType = 2, @ReferenceID = @Duty, @VerificationStatus = 2;

-- ---- Settings (valid)
PRINT '--- Settings: global change + employee override + override removal (expect version delta 3, history 3)';
DECLARE @v0 BIGINT = (SELECT Version FROM dbo.AppSettingsVersion);
EXEC dbo.usp_AppSettings_Set @SettingKey = 'GPSUpdateIntervalSeconds', @ScopeType = 'Global', @SettingValue = N'120', @Reason = N'smoke';
EXEC dbo.usp_AppSettings_Set @SettingKey = 'BlockMockLocation', @ScopeType = 'Employee', @ScopeID = @Emp, @SettingValue = N'NO', @Reason = N'smoke';
SELECT 'EffectiveForEmployee' AS [Check], dbo.ufn_AppSettings_GetEffective('BlockMockLocation', @Emp) AS EmployeeValue,
       dbo.ufn_AppSettings_GetEffective('BlockMockLocation', NULL) AS GlobalValue;
EXEC dbo.usp_AppSettings_Set @SettingKey = 'BlockMockLocation', @ScopeType = 'Employee', @ScopeID = @Emp, @SettingValue = NULL, @Reason = N'smoke';
EXEC dbo.usp_AppSettings_Set @SettingKey = 'GPSUpdateIntervalSeconds', @ScopeType = 'Global', @SettingValue = N'120';   -- unchanged → no bump
SELECT 'SettingsVersionDelta' AS [Check], (SELECT Version FROM dbo.AppSettingsVersion) - @v0 AS Delta,
       (SELECT COUNT(*) FROM dbo.AppSettingsHistory WHERE Reason = N'smoke') AS HistoryRows;

-- ---- Lockout
PRINT '--- 5 failed logins → locked (MaxFailedLogins 5)';
EXEC dbo.usp_AppEmployee_RecordFailedLogin @EmployeeID = @Emp, @DeviceID = @Dev;
EXEC dbo.usp_AppEmployee_RecordFailedLogin @EmployeeID = @Emp, @DeviceID = @Dev;
EXEC dbo.usp_AppEmployee_RecordFailedLogin @EmployeeID = @Emp, @DeviceID = @Dev;
EXEC dbo.usp_AppEmployee_RecordFailedLogin @EmployeeID = @Emp, @DeviceID = @Dev;
EXEC dbo.usp_AppEmployee_RecordFailedLogin @EmployeeID = @Emp, @DeviceID = @Dev;
EXEC dbo.usp_AppEmployee_RecordSuccessfulLogin @EmployeeID = @Emp, @DeviceID = @Dev, @AppVersion = N'1.0.0', @Result = 8;
SELECT 'AfterSuccess' AS [Check], FailedCount, LockoutEndUtc FROM dbo.AppUserCredential WHERE EmployeeID = @Emp;

-- ---- Refresh token rotation & reuse detection
PRINT '--- Token issue, rotate (0), reuse old (3 → family revoked), rotate newest (3)';
DECLARE @h1 CHAR(64) = LOWER(CONVERT(CHAR(64), HASHBYTES('SHA2_256', 'tok1'), 2)),
        @h2 CHAR(64) = LOWER(CONVERT(CHAR(64), HASHBYTES('SHA2_256', 'tok2'), 2)),
        @h3 CHAR(64) = LOWER(CONVERT(CHAR(64), HASHBYTES('SHA2_256', 'tok3'), 2)),
        @h4 CHAR(64) = LOWER(CONVERT(CHAR(64), HASHBYTES('SHA2_256', 'tok4'), 2));
DECLARE @exp DATETIME2(3) = DATEADD(DAY, 30, SYSUTCDATETIME());
EXEC dbo.usp_AppRefreshToken_Issue @EmployeeID = @Emp, @TokenHash = @h1, @ExpiresUtc = @exp, @DeviceID = @Dev;
EXEC dbo.usp_AppRefreshToken_Rotate @OldHash = @h1, @NewHash = @h2, @NewExpiresUtc = @exp, @DeviceID = @Dev;
EXEC dbo.usp_AppRefreshToken_Rotate @OldHash = @h1, @NewHash = @h3, @NewExpiresUtc = @exp, @DeviceID = @Dev;
EXEC dbo.usp_AppRefreshToken_Rotate @OldHash = @h2, @NewHash = @h4, @NewExpiresUtc = @exp, @DeviceID = @Dev;
SELECT 'TokensActive' AS [Check], COUNT(*) AS ActiveTokens FROM dbo.AppRefreshToken WHERE EmployeeID = @Emp AND RevokedUtc IS NULL;
SELECT 'SecurityEvents' AS [Check], EventType, COUNT(*) AS N FROM dbo.AppSecurityEvent WHERE EmployeeID = @Emp GROUP BY EventType;

-- ---- Minimal attendance/visit/fuel rows so the reports have data
DECLARE @Att UNIQUEIDENTIFIER = NEWID(), @Vt INT = (SELECT VisitTypeID FROM dbo.AppVisitTypeMaster WHERE VisitTypeCode = 'CUSTOMER');
INSERT dbo.AppAttendance (AttendanceID, EmployeeID, DeviceID, AttendanceType, Category, AttendanceDateLocal, DeviceCaptureTimeUtc, Latitude, Longitude)
VALUES (@Att, @Emp, @Dev, 1, 3, @today, @t0, 26.912434, 75.787270);
INSERT dbo.AppEvidence (EvidenceID, OwnerType, OwnerID, EmployeeID, Kind, DeclaredSha256, DeclaredSizeBytes, CapturedUtc)
VALUES (NEWID(), 1, @Att, @Emp, 1, LOWER(CONVERT(CHAR(64), HASHBYTES('SHA2_256', 'selfie'), 2)), 123456, @t0);
INSERT dbo.AppVisitMaster (VisitID, EmployeeID, DeviceID, VisitTypeID, PartyName, DeviceCreatedUtc, VisitDateLocal, Status, DeviceCheckInUtc, DeviceCheckOutUtc)
VALUES (NEWID(), @Emp, @Dev, @Vt, N'Test Party', @t0, @today, 3, @t0, DATEADD(MINUTE, 42, @t0));
INSERT dbo.AppFuelTransaction (FuelTransactionID, EmployeeID, DeviceID, FuelType, VehicleNumber, VehicleNumberNormalized, OdometerKm, Rate, Quantity, Amount,
                               DeviceCaptureTimeUtc, TransactionDateLocal, BillNumber, BillNumberNormalized)
VALUES (NEWID(), @Emp, @Dev, 1, N'RJ 14 AB 1234', 'RJ14AB1234', 45210, 104.72, 20.000, 2094.40, @t0, @today, N'B-77', 'B77');
SELECT 'EvidenceView' AS [Check], COUNT(*) AS N FROM dbo.vw_AppAttendanceEvidence WHERE AttendanceID = @Att;
SELECT 'VisitDuration' AS [Check], DurationMinutes FROM dbo.AppVisitMaster WHERE EmployeeID = @Emp;

PRINT '--- Reports';
EXEC dbo.usp_Report_DailyAttendance @DateLocal = @today, @DepartmentID = @Dept;
EXEC dbo.usp_Report_MissingAttendance @DateLocal = @today;
DECLARE @f DATE = DATEADD(DAY, -1, @today);
EXEC dbo.usp_Report_FuelByVehicle @FromLocal = @f, @ToLocal = @today;
EXEC dbo.usp_Report_VisitSummary @FromLocal = @f, @ToLocal = @today, @EmployeeID = NULL;
EXEC dbo.usp_Report_SyncHealth;
PRINT '--- Dashboard KPIs';
EXEC dbo.usp_Dashboard_Kpis @DateLocal = @today, @DepartmentID = NULL;

-- ---- Audit hash chain
PRINT '--- Audit: 3 inserts (one with 20,000-char NewValues → multi-chunk hashing) + verify';
DECLARE @big NVARCHAR(MAX) = REPLICATE(CAST(N'अ' AS NVARCHAR(MAX)), 20000);
EXEC dbo.usp_AppAuditLog_Insert @ActorEmployeeId = @Emp, @ActorType = 'Employee', @Action = 'Login', @EntityType = 'AppEmployee', @EntityId = N'1', @IpAddress = '10.0.0.1';
EXEC dbo.usp_AppAuditLog_Insert @ActorEmployeeId = @Emp, @ActorType = 'Admin', @Action = 'SettingChanged', @EntityType = 'AppSettings', @EntityId = N'GPSUpdateIntervalSeconds', @OldValues = N'{"v":"300"}', @NewValues = N'{"v":"120"}', @CorrelationId = 'corr-1';
EXEC dbo.usp_AppAuditLog_Insert @ActorEmployeeId = NULL, @ActorType = 'System', @Action = 'BigPayload', @EntityType = 'Test', @NewValues = @big;
EXEC dbo.usp_AppAuditLog_VerifyChain @FromAuditID = NULL, @ToAuditID = NULL;

PRINT '--- Audit tamper detection (trigger disabled by dbo inside this rolled-back transaction)';
DISABLE TRIGGER dbo.TR_AppAuditLog_BlockModify ON dbo.AppAuditLog;
DECLARE @second BIGINT = (SELECT MIN(AuditID) + 1 FROM dbo.AppAuditLog);
UPDATE dbo.AppAuditLog SET NewValues = N'{"v":"999"}' WHERE AuditID = @second;
EXEC dbo.usp_AppAuditLog_VerifyChain;   -- expect IsValid 0, RowHashMismatch at @second
DELETE dbo.AppAuditLog WHERE AuditID = @second;
EXEC dbo.usp_AppAuditLog_VerifyChain;   -- expect IsValid 0, PrevHashMismatch at the row after the deleted one
ENABLE TRIGGER dbo.TR_AppAuditLog_BlockModify ON dbo.AppAuditLog;

ROLLBACK TRANSACTION;
PRINT 'Transaction rolled back.';
GO

PRINT '=== C. AppAuditLog UPDATE / DELETE must fail (trigger) ===';
SET XACT_ABORT OFF;
EXEC dbo.usp_AppAuditLog_Insert @ActorType = 'System', @Action = 'SmokeTrigger', @EntityType = 'Test';
BEGIN TRY UPDATE dbo.AppAuditLog SET Action = 'x'; PRINT 'FAIL: update allowed'; END TRY
BEGIN CATCH PRINT 'OK UPDATE blocked: ' + CAST(ERROR_NUMBER() AS VARCHAR(10)) + ' ' + ERROR_MESSAGE(); END CATCH;
GO
BEGIN TRY DELETE dbo.AppAuditLog; PRINT 'FAIL: delete allowed'; END TRY
BEGIN CATCH PRINT 'OK DELETE blocked: ' + CAST(ERROR_NUMBER() AS VARCHAR(10)) + ' ' + ERROR_MESSAGE(); END CATCH;
GO
EXEC dbo.usp_AppAuditLog_VerifyChain;
GO

PRINT '=== D. Retention guards ===';
DECLARE @now DATETIME2(3) = SYSUTCDATETIME();
BEGIN TRY EXEC dbo.usp_Retention_ArchiveGps @CutoffUtc = @now; PRINT 'FAIL'; END TRY
BEGIN CATCH PRINT 'OK refused: ' + CAST(ERROR_NUMBER() AS VARCHAR(10)) + ' ' + ERROR_MESSAGE(); END CATCH;
GO
DECLARE @d DATETIME2(3) = DATEADD(DAY, -300, SYSUTCDATETIME());
BEGIN TRY EXEC dbo.usp_Retention_MarkEvidenceForDeletion @CutoffUtc = @d; PRINT 'FAIL'; END TRY
BEGIN CATCH PRINT 'OK refused: ' + CAST(ERROR_NUMBER() AS VARCHAR(10)) + ' ' + ERROR_MESSAGE(); END CATCH;
GO
BEGIN TRAN;
BEGIN TRY EXEC dbo.usp_Retention_PurgeExpiredTokens; PRINT 'FAIL'; END TRY
BEGIN CATCH PRINT 'OK refused inside transaction: ' + CAST(ERROR_NUMBER() AS VARCHAR(10)) + ' ' + ERROR_MESSAGE(); END CATCH;
IF @@TRANCOUNT > 0 ROLLBACK;
GO
EXEC dbo.usp_Retention_ArchiveGps;            -- default cutoff (now - 180 d): 0 rows
EXEC dbo.usp_Retention_PurgeGpsArchive;       -- default cutoff (now - 365 d): 0 rows
EXEC dbo.usp_Retention_MarkEvidenceForDeletion;
EXEC dbo.usp_Retention_PurgeExpiredTokens;
EXEC dbo.usp_Retention_PurgeOperationalLogs;
SELECT JobName, Status, RowsAffected, LEFT(Message, 80) AS Message FROM dbo.AppRetentionRun ORDER BY RetentionRunID;
GO

PRINT '=== E. Nothing fake left behind ===';
SELECT (SELECT COUNT(*) FROM dbo.AppEmployee) AS Employees, (SELECT COUNT(*) FROM dbo.AppUserCredential) AS Credentials,
       (SELECT COUNT(*) FROM dbo.AppEmployeeGPSLog) AS GpsRows, (SELECT COUNT(*) FROM dbo.AppAttendance) AS Attendance,
       (SELECT COUNT(*) FROM dbo.AppAlert) AS Alerts, (SELECT COUNT(*) FROM dbo.AppRefreshToken) AS Tokens,
       (SELECT Version FROM dbo.AppSettingsVersion) AS SettingsVersion,
       (SELECT COUNT(*) FROM dbo.AppAuditLog) AS AuditRows_FromSectionC;
SELECT 'Seed' AS What, (SELECT COUNT(*) FROM dbo.AppRole) AS Roles, (SELECT COUNT(*) FROM dbo.AppPermission) AS Permissions,
       (SELECT COUNT(*) FROM dbo.AppRolePermission) AS RolePermissions, (SELECT COUNT(*) FROM dbo.AppSettings) AS Settings,
       (SELECT COUNT(*) FROM dbo.AppVisitTypeMaster) AS VisitTypes, (SELECT COUNT(*) FROM dbo.AppVisitPurposeMaster) AS Purposes,
       (SELECT COUNT(*) FROM dbo.AppDepartment) AS Departments, (SELECT COUNT(*) FROM dbo.AppCompanyProfile) AS CompanyProfile;
SELECT r.RoleName, r.DataScope, COUNT(rp.PermissionID) AS Permissions FROM dbo.AppRole r LEFT JOIN dbo.AppRolePermission rp ON rp.RoleID = r.RoleID GROUP BY r.RoleName, r.DataScope ORDER BY r.RoleName;
GO
