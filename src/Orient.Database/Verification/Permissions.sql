-- Permission test (EXECUTE AS login-less users in each role). NOT part of the migrations. Run against a verification database:
-- sqlcmd -S "(localdb)\MSSQLLocalDB" -d OrientFieldForce_Verify -E -b -I -W -s "|" -i Permissions.sql
SET NOCOUNT ON;
SET XACT_ABORT OFF;
CREATE USER zz_app WITHOUT LOGIN;    EXEC sp_addrolemember N'orient_app_role', N'zz_app';
CREATE USER zz_report WITHOUT LOGIN; EXEC sp_addrolemember N'orient_report_role', N'zz_report';
CREATE USER zz_worker WITHOUT LOGIN; EXEC sp_addrolemember N'orient_worker_role', N'zz_worker';

DECLARE @r TABLE (Who SYSNAME, Test VARCHAR(80), Outcome VARCHAR(200));

EXECUTE AS USER = N'zz_app';
BEGIN TRY UPDATE dbo.AppAuditLog SET Action = 'x' WHERE 1 = 0; INSERT @r VALUES ('app', 'UPDATE AppAuditLog', 'ALLOWED (BAD)'); END TRY
BEGIN CATCH INSERT @r VALUES ('app', 'UPDATE AppAuditLog', 'denied ' + CAST(ERROR_NUMBER() AS VARCHAR(10))); END CATCH;
BEGIN TRY INSERT dbo.AppAuditLog (OccurredUtc, ActorType, Action, EntityType, PrevHash, RowHash) VALUES (SYSUTCDATETIME(), 'x', 'x', 'x', 0x00, 0x00); INSERT @r VALUES ('app', 'INSERT AppAuditLog directly', 'ALLOWED (BAD)'); END TRY
BEGIN CATCH INSERT @r VALUES ('app', 'INSERT AppAuditLog directly', 'denied ' + CAST(ERROR_NUMBER() AS VARCHAR(10))); END CATCH;
BEGIN TRY EXEC dbo.usp_AppAuditLog_Insert @ActorType = 'System', @Action = 'PermTest', @EntityType = 'Test'; INSERT @r VALUES ('app', 'EXEC usp_AppAuditLog_Insert', 'allowed (ok)'); END TRY
BEGIN CATCH INSERT @r VALUES ('app', 'EXEC usp_AppAuditLog_Insert', 'FAILED ' + ERROR_MESSAGE()); END CATCH;
BEGIN TRY DELETE dbo.AppAttendance WHERE 1 = 0; INSERT @r VALUES ('app', 'DELETE AppAttendance', 'ALLOWED (BAD)'); END TRY
BEGIN CATCH INSERT @r VALUES ('app', 'DELETE AppAttendance', 'denied ' + CAST(ERROR_NUMBER() AS VARCHAR(10))); END CATCH;
BEGIN TRY UPDATE dbo.AppSettings SET SettingValue = SettingValue WHERE 1 = 0; INSERT @r VALUES ('app', 'UPDATE AppSettings directly', 'ALLOWED (BAD)'); END TRY
BEGIN CATCH INSERT @r VALUES ('app', 'UPDATE AppSettings directly', 'denied ' + CAST(ERROR_NUMBER() AS VARCHAR(10))); END CATCH;
BEGIN TRY EXEC dbo.usp_AppSettings_Set @SettingKey = 'GpsBatchSize', @SettingValue = N'200'; INSERT @r VALUES ('app', 'EXEC usp_AppSettings_Set', 'ALLOWED (BAD)'); END TRY
BEGIN CATCH INSERT @r VALUES ('app', 'EXEC usp_AppSettings_Set', 'denied ' + CAST(ERROR_NUMBER() AS VARCHAR(10))); END CATCH;
BEGIN TRY EXEC dbo.usp_Retention_PurgeExpiredTokens; INSERT @r VALUES ('app', 'EXEC usp_Retention_PurgeExpiredTokens', 'ALLOWED (BAD)'); END TRY
BEGIN CATCH INSERT @r VALUES ('app', 'EXEC usp_Retention_PurgeExpiredTokens', 'denied ' + CAST(ERROR_NUMBER() AS VARCHAR(10))); END CATCH;
BEGIN TRY DECLARE @p dbo.GpsPointTableType; DECLARE @d UNIQUEIDENTIFIER = NEWID(), @b UNIQUEIDENTIFIER = NEWID();
          EXEC dbo.usp_AppEmployeeGPSLog_InsertBatch @EmployeeID = 1, @DeviceID = @d, @BatchID = @b, @Points = @p; INSERT @r VALUES ('app', 'GPS TVP + proc', 'reached proc'); END TRY
BEGIN CATCH INSERT @r VALUES ('app', 'GPS TVP + proc', CASE WHEN ERROR_NUMBER() = 50400 THEN 'allowed (proc ran, refused unknown device 50400)' ELSE 'FAILED ' + ERROR_MESSAGE() END); END CATCH;
BEGIN TRY DELETE dbo.AppEmployeeGPSLog WHERE 1 = 0; INSERT @r VALUES ('app', 'DELETE AppEmployeeGPSLog', 'ALLOWED (BAD)'); END TRY
BEGIN CATCH INSERT @r VALUES ('app', 'DELETE AppEmployeeGPSLog', 'denied ' + CAST(ERROR_NUMBER() AS VARCHAR(10))); END CATCH;
REVERT;

EXECUTE AS USER = N'zz_report';
BEGIN TRY DECLARE @c INT = (SELECT COUNT(*) FROM dbo.AppUserCredential); INSERT @r VALUES ('report', 'SELECT AppUserCredential', 'ALLOWED (BAD)'); END TRY
BEGIN CATCH INSERT @r VALUES ('report', 'SELECT AppUserCredential', 'denied ' + CAST(ERROR_NUMBER() AS VARCHAR(10))); END CATCH;
BEGIN TRY DECLARE @c2 INT = (SELECT COUNT(*) FROM dbo.AppEmployee); INSERT @r VALUES ('report', 'SELECT AppEmployee', 'allowed (ok)'); END TRY
BEGIN CATCH INSERT @r VALUES ('report', 'SELECT AppEmployee', 'FAILED'); END CATCH;
BEGIN TRY DECLARE @dt DATE = CAST(SYSUTCDATETIME() AS DATE); EXEC dbo.usp_Dashboard_Kpis @DateLocal = @dt; INSERT @r VALUES ('report', 'EXEC usp_Dashboard_Kpis', 'allowed (ok)'); END TRY
BEGIN CATCH INSERT @r VALUES ('report', 'EXEC usp_Dashboard_Kpis', 'FAILED ' + ERROR_MESSAGE()); END CATCH;
BEGIN TRY EXEC dbo.usp_AppAlert_Raise @AlertType = 1, @Severity = 1, @DedupKey = N'x', @Title = N'x'; INSERT @r VALUES ('report', 'EXEC usp_AppAlert_Raise', 'ALLOWED (BAD)'); END TRY
BEGIN CATCH INSERT @r VALUES ('report', 'EXEC usp_AppAlert_Raise', 'denied ' + CAST(ERROR_NUMBER() AS VARCHAR(10))); END CATCH;
REVERT;

EXECUTE AS USER = N'zz_worker';
BEGIN TRY DECLARE @c3 INT = (SELECT COUNT(*) FROM dbo.AppRefreshToken); INSERT @r VALUES ('worker', 'SELECT AppRefreshToken', 'ALLOWED (BAD)'); END TRY
BEGIN CATCH INSERT @r VALUES ('worker', 'SELECT AppRefreshToken', 'denied ' + CAST(ERROR_NUMBER() AS VARCHAR(10))); END CATCH;
BEGIN TRY DECLARE @c4 INT = (SELECT COUNT(*) FROM archive.AppEmployeeGPSLogArchive); INSERT @r VALUES ('worker', 'SELECT archive table', 'allowed'); END TRY
BEGIN CATCH INSERT @r VALUES ('worker', 'SELECT archive table', 'denied ' + CAST(ERROR_NUMBER() AS VARCHAR(10))); END CATCH;
REVERT;

SELECT Who, Test, Outcome FROM @r;
DROP USER zz_app; DROP USER zz_report; DROP USER zz_worker;
SELECT 'perm-test users left: ' + CAST(COUNT(*) AS VARCHAR) FROM sys.database_principals WHERE name LIKE 'zz[_]%';
