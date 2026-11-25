-- =====================================================================================================
-- EnterpriseSmoke.sql — smoke test for migrations 0019-0026. NOT a migration.
-- Run ONLY against a throwaway verification database whose name starts with OrientEnt_ (the data is committed;
-- drop the database afterwards):
--   sqlcmd -S "(localdb)\OrientSql2014" -d OrientEnt_Verify14 -E -b -I -f 65001 -W -s "|" -i EnterpriseSmoke.sql
-- Output: one row per check (Area, Test, Expected, Actual, Result PASS/FAIL) + a summary row.
-- =====================================================================================================
SET NOCOUNT ON;
SET XACT_ABORT OFF;
IF DB_NAME() NOT LIKE N'OrientEnt[_]%'
BEGIN
    RAISERROR(N'EnterpriseSmoke.sql must only run in a throwaway OrientEnt_* database.', 16, 1);
    SET NOEXEC ON;
END
GO

IF OBJECT_ID(N'tempdb..#r') IS NOT NULL DROP TABLE #r;
CREATE TABLE #r (ID INT IDENTITY, Area VARCHAR(20), Test VARCHAR(120), Expected NVARCHAR(400), Actual NVARCHAR(400));
GO
IF OBJECT_ID(N'tempdb..#Acc') IS NOT NULL DROP PROCEDURE #Acc;
GO
-- accessible test employees (codes) of a viewer, comma separated and sorted
CREATE PROCEDURE #Acc @Code NVARCHAR(30), @Out NVARCHAR(400) OUTPUT
AS
BEGIN
    DECLARE @id INT = (SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = @Code);
    SET @Out = ISNULL(STUFF((SELECT N',' + e.EmployeeCode
                             FROM dbo.fn_AppAccessibleEmployees(@id) AS f
                             JOIN dbo.AppEmployee AS e ON e.EmployeeID = f.EmployeeID
                             ORDER BY e.EmployeeCode FOR XML PATH('')), 1, 1, N''), N'(none)');
END;
GO

-- ===================================================================================== test data
DECLARE @D1 INT, @D2 INT, @D3 INT, @U1 INT;
INSERT dbo.AppDepartment (DepartmentCode, DepartmentName) VALUES (N'ZT_D1', N'Test D1'); SET @D1 = SCOPE_IDENTITY();
INSERT dbo.AppDepartment (DepartmentCode, DepartmentName) VALUES (N'ZT_D2', N'Test D2'); SET @D2 = SCOPE_IDENTITY();
INSERT dbo.AppDepartment (DepartmentCode, DepartmentName) VALUES (N'ZT_D3', N'Test D3'); SET @D3 = SCOPE_IDENTITY();
INSERT dbo.AppUnit (UnitCode, UnitName, DepartmentID) VALUES (N'ZT_U1', N'Test U1', @D3); SET @U1 = SCOPE_IDENTITY();

-- M (team) ← A ← B ← C : three levels below M, spread over three departments
INSERT dbo.AppEmployee (EmployeeCode, FullName, DepartmentID) VALUES
 (N'ZT_M', N'Manager', @D1), (N'ZT_A', N'Level 1', @D2), (N'ZT_B', N'Level 2', @D3), (N'ZT_C', N'Level 3', @D1),
 (N'ZT_X', N'Other D1', @D1), (N'ZT_Y', N'Other D2', @D2), (N'ZT_W', N'Other D3', @D3),
 (N'ZT_S', N'Self user', @D1), (N'ZT_DV', N'Dept viewer', @D1), (N'ZT_SA', N'Super admin', @D2),
 (N'ZT_P', N'Cycle P', @D2), (N'ZT_Q', N'Cycle Q', @D2), (N'ZT_IN', N'Inactive', @D1);
INSERT dbo.AppEmployee (EmployeeCode, FullName, DepartmentID, UnitID) VALUES (N'ZT_Z', N'Unit U1 member', @D3, @U1);
UPDATE dbo.AppEmployee SET ManagerEmployeeID = (SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_M') WHERE EmployeeCode = N'ZT_A';
UPDATE dbo.AppEmployee SET ManagerEmployeeID = (SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_A') WHERE EmployeeCode = N'ZT_B';
UPDATE dbo.AppEmployee SET ManagerEmployeeID = (SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_B') WHERE EmployeeCode = N'ZT_C';
UPDATE dbo.AppEmployee SET ManagerEmployeeID = (SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_Q') WHERE EmployeeCode = N'ZT_P';
UPDATE dbo.AppEmployee SET ManagerEmployeeID = (SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_P') WHERE EmployeeCode = N'ZT_Q';
UPDATE dbo.AppEmployee SET IsActive = 0 WHERE EmployeeCode = N'ZT_IN';

-- credentials (dummy hash value, not a password) so AccessVersion exists
INSERT dbo.AppUserCredential (EmployeeID, PasswordHash) SELECT EmployeeID, 'smoke-test-not-a-hash' FROM dbo.AppEmployee WHERE EmployeeCode LIKE N'ZT[_]%';

INSERT dbo.AppUserRole (EmployeeID, RoleID)
SELECT e.EmployeeID, r.RoleID
FROM dbo.AppEmployee AS e
JOIN dbo.AppRole AS r ON r.RoleName = CASE e.EmployeeCode WHEN N'ZT_M' THEN N'Supervisor' WHEN N'ZT_P' THEN N'Supervisor'
                                                          WHEN N'ZT_SA' THEN N'SuperAdmin' ELSE N'Employee' END
WHERE e.EmployeeCode LIKE N'ZT[_]%';
INSERT dbo.AppUserRole (EmployeeID, RoleID)   -- M is also Employee (self) → broadest = team
SELECT EmployeeID, (SELECT RoleID FROM dbo.AppRole WHERE RoleName = N'Employee') FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_M';

-- DV: scope override 'dept' + assigned unit U1;  M: assigned department D2
INSERT dbo.AppUserDataScope (EmployeeID, DataScope, Reason) SELECT EmployeeID, 'dept', N'smoke' FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_DV';
INSERT dbo.AppUserScopeAssignment (EmployeeID, ScopeType, ScopeID) SELECT EmployeeID, 'U', @U1 FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_DV';
INSERT dbo.AppUserScopeAssignment (EmployeeID, ScopeType, ScopeID) SELECT EmployeeID, 'D', @D2 FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_M';
GO

-- ===================================================================================== fn_AppAccessibleEmployees
DECLARE @o NVARCHAR(400), @total INT = (SELECT COUNT(*) FROM dbo.AppEmployee);
EXEC #Acc N'ZT_S', @o OUTPUT;   INSERT #r VALUES ('Scope', 'self scope (Employee role)', N'ZT_S', @o);
EXEC #Acc N'ZT_M', @o OUTPUT;   INSERT #r VALUES ('Scope', 'team scope: 3-level hierarchy + assigned dept D2 + self', N'ZT_A,ZT_B,ZT_C,ZT_M,ZT_P,ZT_Q,ZT_SA,ZT_Y', @o);
EXEC #Acc N'ZT_DV', @o OUTPUT;  INSERT #r VALUES ('Scope', 'dept scope override: own dept D1 + assigned unit U1 + self', N'ZT_C,ZT_DV,ZT_IN,ZT_M,ZT_S,ZT_X,ZT_Z', @o);
EXEC #Acc N'ZT_P', @o OUTPUT;   INSERT #r VALUES ('Scope', 'team scope with manager cycle P<->Q terminates', N'ZT_P,ZT_Q', @o);
EXEC #Acc N'ZT_IN', @o OUTPUT;  INSERT #r VALUES ('Scope', 'inactive viewer sees nobody', N'(none)', @o);
INSERT #r SELECT 'Scope', 'all scope (SuperAdmin) = every employee', CAST(@total AS NVARCHAR(10)),
       CAST((SELECT COUNT(*) FROM dbo.fn_AppAccessibleEmployees((SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_SA'))) AS NVARCHAR(10));
INSERT #r SELECT 'Scope', 'effective scope of M / DV / S / SA', N'team/User:dept/self/all',
       (SELECT DataScope FROM dbo.fn_AppUserEffectiveDataScope((SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_M'))) + N'/'
     + (SELECT ScopeSource + ':' + DataScope FROM dbo.fn_AppUserEffectiveDataScope((SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_DV'))) + N'/'
     + (SELECT DataScope FROM dbo.fn_AppUserEffectiveDataScope((SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_S'))) + N'/'
     + (SELECT DataScope FROM dbo.fn_AppUserEffectiveDataScope((SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_SA')));
INSERT #r SELECT 'Scope', 'object type of fn_AppAccessibleEmployees', N'IF', (SELECT type FROM sys.objects WHERE object_id = OBJECT_ID(N'dbo.fn_AppAccessibleEmployees'));
GO

-- ===================================================================================== effective permissions (deny wins)
DECLARE @S INT = (SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_S');
DECLARE @SA INT = (SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_SA');
DECLARE @M INT = (SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_M');
DECLARE @IN INT = (SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_IN');
DECLARE @past DATETIME2(3) = DATEADD(DAY, -1, SYSUTCDATETIME()), @future DATETIME2(3) = DATEADD(DAY, 7, SYSUTCDATETIME());

INSERT #r SELECT 'Perm', 'Employee role: count / has attendance.mark / has leave.admin', N'19/1/0',
       CONCAT((SELECT COUNT(*) FROM dbo.fn_AppEffectivePermissions(@S)), '/',
              (SELECT COUNT(*) FROM dbo.fn_AppEffectivePermissions(@S) WHERE PermissionCode = 'attendance.mark'), '/',
              (SELECT COUNT(*) FROM dbo.fn_AppEffectivePermissions(@S) WHERE PermissionCode = 'leave.admin'));

INSERT dbo.AppUserPermissionOverride (EmployeeID, PermissionID, Effect, ExpiresUtc, Reason)
SELECT @S, PermissionID, x.Effect, x.Exp, N'smoke'
FROM (VALUES ('attendance.mark', 'D', CAST(NULL AS DATETIME2(3))), ('duty.start', 'D', @past),
             ('leave.admin', 'G', @future), ('salaryslip.admin', 'G', @past)) AS x (Code, Effect, Exp)
JOIN dbo.AppPermission AS p ON p.PermissionCode = x.Code;
INSERT #r SELECT 'Perm', 'deny override removes role grant / expired deny ignored / grant adds / expired grant ignored', N'0/1/1/0/19',
       CONCAT((SELECT COUNT(*) FROM dbo.fn_AppEffectivePermissions(@S) WHERE PermissionCode = 'attendance.mark'), '/',
              (SELECT COUNT(*) FROM dbo.fn_AppEffectivePermissions(@S) WHERE PermissionCode = 'duty.start'), '/',
              (SELECT COUNT(*) FROM dbo.fn_AppEffectivePermissions(@S) WHERE PermissionCode = 'leave.admin'), '/',
              (SELECT COUNT(*) FROM dbo.fn_AppEffectivePermissions(@S) WHERE PermissionCode = 'salaryslip.admin'), '/',
              (SELECT COUNT(*) FROM dbo.fn_AppEffectivePermissions(@S)));

INSERT dbo.AppUserPermissionOverride (EmployeeID, PermissionID, Effect, Reason)
SELECT @SA, PermissionID, 'D', N'smoke' FROM dbo.AppPermission WHERE PermissionCode = 'access.manage';
INSERT #r SELECT 'Perm', 'deny wins over SuperAdmin role grant (count 63 -> 62, access.manage gone)', N'62/0',
       CONCAT((SELECT COUNT(*) FROM dbo.fn_AppEffectivePermissions(@SA)), '/',
              (SELECT COUNT(*) FROM dbo.fn_AppEffectivePermissions(@SA) WHERE PermissionCode = 'access.manage'));

UPDATE dbo.AppRole SET IsActive = 0 WHERE RoleName = N'Supervisor';
INSERT #r SELECT 'Perm', 'inactive role grants nothing (M loses leave.approve.team; scope falls back to self)', N'0/self',
       CONCAT((SELECT COUNT(*) FROM dbo.fn_AppEffectivePermissions(@M) WHERE PermissionCode = 'leave.approve.team'), '/',
              (SELECT DataScope FROM dbo.fn_AppUserEffectiveDataScope(@M)));
UPDATE dbo.AppRole SET IsActive = 1 WHERE RoleName = N'Supervisor';
INSERT #r SELECT 'Perm', 'inactive employee has no permissions', N'0', CAST((SELECT COUNT(*) FROM dbo.fn_AppEffectivePermissions(@IN)) AS NVARCHAR(10));

-- the procedure itself (RS1 is captured; RS2 shown below)
DECLARE @rs1 TABLE (PermissionID INT, PermissionCode VARCHAR(64));
BEGIN TRY
    INSERT @rs1 EXEC dbo.usp_AppAccess_GetEffective @EmployeeID = @S;
    INSERT #r VALUES ('Perm', 'usp_AppAccess_GetEffective (INSERT-EXEC must fail: 2 result sets)', N'error', N'no error (unexpected)');
END TRY
BEGIN CATCH
    INSERT #r VALUES ('Perm', 'usp_AppAccess_GetEffective returns 2 result sets (INSERT-EXEC refuses)', N'error 213', N'error ' + CAST(ERROR_NUMBER() AS NVARCHAR(10)));
END CATCH
GO
PRINT '--- usp_AppAccess_GetEffective for ZT_S (RS1 permissions, RS2 summary):';
DECLARE @S INT = (SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_S');
EXEC dbo.usp_AppAccess_GetEffective @EmployeeID = @S;
DECLARE @IN INT = (SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_IN');
PRINT '--- usp_AppAccess_GetEffective for inactive ZT_IN:';
EXEC dbo.usp_AppAccess_GetEffective @EmployeeID = @IN;
GO

-- ===================================================================================== usp_AppAccess_Touch
DECLARE @S INT = (SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_S');
DECLARE @M INT = (SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_M');
DECLARE @P INT = (SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_P');
DECLARE @X INT = (SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_X');
DECLARE @sup INT = (SELECT RoleID FROM dbo.AppRole WHERE RoleName = N'Supervisor');
DECLARE @t TABLE (RowsAffected INT);
DECLARE @vS0 INT = (SELECT AccessVersion FROM dbo.AppUserCredential WHERE EmployeeID = @S),
        @vM0 INT = (SELECT AccessVersion FROM dbo.AppUserCredential WHERE EmployeeID = @M),
        @vP0 INT = (SELECT AccessVersion FROM dbo.AppUserCredential WHERE EmployeeID = @P),
        @vX0 INT = (SELECT AccessVersion FROM dbo.AppUserCredential WHERE EmployeeID = @X);
INSERT @t EXEC dbo.usp_AppAccess_Touch @EmployeeID = @S;
INSERT @t EXEC dbo.usp_AppAccess_Touch @RoleID = @sup;
INSERT #r SELECT 'Touch', 'RowsAffected employee / role (2 Supervisor holders in test data)', N'1/2',
       CONCAT((SELECT MIN(RowsAffected) FROM @t), '/', (SELECT MAX(RowsAffected) FROM @t));
INSERT #r SELECT 'Touch', 'AccessVersion delta S/M/P/X (X untouched)', N'1/1/1/0',
       CONCAT((SELECT AccessVersion FROM dbo.AppUserCredential WHERE EmployeeID = @S) - @vS0, '/',
              (SELECT AccessVersion FROM dbo.AppUserCredential WHERE EmployeeID = @M) - @vM0, '/',
              (SELECT AccessVersion FROM dbo.AppUserCredential WHERE EmployeeID = @P) - @vP0, '/',
              (SELECT AccessVersion FROM dbo.AppUserCredential WHERE EmployeeID = @X) - @vX0);
BEGIN TRY EXEC dbo.usp_AppAccess_Touch; INSERT #r VALUES ('Touch', 'no parameters refused', N'50141', N'no error'); END TRY
BEGIN CATCH INSERT #r VALUES ('Touch', 'no parameters refused', N'50141', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
GO

-- ===================================================================================== AppAuditEvent
-- (a) three "old" rows (400 days) written directly as dbo with a correct chain, to test the retention archive
DECLARE @i INT = 1, @prev BINARY(32), @h BINARY(32), @u UNIQUEIDENTIFIER, @t DATETIME2(3), @id BIGINT;
WHILE @i <= 3
BEGIN
    SELECT @prev = LastRowHash FROM dbo.AppAuditEventHead WHERE HeadID = 1;
    SELECT @u = NEWID(), @t = DATEADD(DAY, -400, DATEADD(SECOND, @i, SYSUTCDATETIME()));
    SET @h = dbo.ufn_AppAuditEvent_ComputeHash(@prev, @u, NULL, NULL, NULL, NULL, 'Smoke', 'OldEvent', NULL, NULL, 'Business', 1, 'Success',
                                               NULL, NULL, NULL, @t, NULL, NULL, NULL, 0, NULL, NULL, NULL, NULL, NULL);
    INSERT dbo.AppAuditEvent (EventUUID, ModuleName, ActionName, EventCategory, EventSeverity, EventResult, ServerReceivedTimeUtc, PrevHash, RowHash)
    VALUES (@u, 'Smoke', 'OldEvent', 'Business', 1, 'Success', @t, @prev, @h);
    SET @id = SCOPE_IDENTITY();
    UPDATE dbo.AppAuditEventHead SET LastAuditEventID = @id, LastRowHash = @h, RowsWritten = RowsWritten + 1 WHERE HeadID = 1;
    IF @i = 1 INSERT #r VALUES ('Audit', 'first row PrevHash = 32 zero bytes', N'1', CASE WHEN @prev = 0x0000000000000000000000000000000000000000000000000000000000000000 THEN N'1' ELSE N'0' END);
    SET @i += 1;
END

-- (b) through the procedure: new / duplicate / long JSON
DECLARE @res TABLE (AuditEventID BIGINT, EventUUID UNIQUEIDENTIFIER, Duplicate BIT, RowHash BINARY(32), ServerReceivedTimeUtc DATETIME2(3));
DECLARE @E1 UNIQUEIDENTIFIER = NEWID(), @dev UNIQUEIDENTIFIER = NEWID(), @long NVARCHAR(MAX) = REPLICATE(CAST(N'{"k":"v"},' AS NVARCHAR(MAX)), 2500);
INSERT @res EXEC dbo.usp_AppAuditEvent_Insert @EventUUID = @E1, @EmployeeID = 1, @EmployeeCode = N'ZT_S', @DeviceID = @dev, @ModuleName = 'Attendance',
     @ActionName = 'AttendanceInitiated', @EntityType = 'Attendance', @EntityID = N'abc', @EventCategory = 'Device', @EventSeverity = 1,
     @EventResult = 'Success', @OfflineEventFlag = 1, @DeviceEventTimeUtc = '2026-11-18T08:00:00', @GpsLatitude = 28.613900, @GpsLongitude = 77.209000,
     @GpsAccuracy = 12.5, @NewValueJson = @long, @AdditionalMetadata = N'{"net":"none"}', @CorrelationID = 'smoke-1';
INSERT @res EXEC dbo.usp_AppAuditEvent_Insert @EventUUID = @E1, @ModuleName = 'Attendance', @ActionName = 'AttendanceInitiated';   -- re-upload
INSERT @res EXEC dbo.usp_AppAuditEvent_Insert @ModuleName = 'Access', @ActionName = 'PermissionDenied', @EventCategory = 'Access', @EventResult = 'Denied', @EventSeverity = 2;
INSERT #r SELECT 'Audit', 'two new inserts → Duplicate 0; same EventUUID again → Duplicate 1 with same AuditEventID', N'2/1/same',
       CONCAT((SELECT COUNT(*) FROM @res WHERE Duplicate = 0), '/',
              (SELECT COUNT(*) FROM @res WHERE Duplicate = 1), '/',
              CASE WHEN (SELECT COUNT(DISTINCT AuditEventID) FROM @res WHERE EventUUID = @E1) = 1 THEN 'same' ELSE 'different' END);
INSERT #r SELECT 'Audit', 'rows stored for that EventUUID', N'1', CAST((SELECT COUNT(*) FROM dbo.AppAuditEvent WHERE EventUUID = @E1) AS NVARCHAR(10));
INSERT #r SELECT 'Audit', 'NULL EventUUID → server generated', N'1', CAST((SELECT COUNT(*) FROM @res WHERE EventUUID IS NOT NULL AND EventUUID <> @E1) AS NVARCHAR(10));
INSERT #r SELECT 'Audit', 'long NewValueJson (25,000 chars) stored intact', N'25000', CAST((SELECT LEN(NewValueJson) FROM dbo.AppAuditEvent WHERE EventUUID = @E1) AS NVARCHAR(10));
BEGIN TRY EXEC dbo.usp_AppAuditEvent_Insert @ModuleName = 'X', @ActionName = 'Y', @EventCategory = 'Bogus'; INSERT #r VALUES ('Audit', 'invalid category refused', N'50221', N'no error'); END TRY
BEGIN CATCH INSERT #r VALUES ('Audit', 'invalid category refused', N'50221', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
GO

DECLARE @v TABLE (IsValid BIT, RowsChecked BIGINT, FirstBroken BIGINT, Problem VARCHAR(30), FromID BIGINT, ToID BIGINT, HeadID BIGINT, HeadHash BINARY(32), HeadMatches BIT);
INSERT @v EXEC dbo.usp_AppAuditEvent_Verify;
INSERT #r SELECT 'Audit', 'verify full chain (5 rows)', N'1/5/1', CONCAT(CAST(IsValid AS INT), '/', RowsChecked, '/', CAST(HeadMatches AS INT)) FROM @v;

-- UPDATE / DELETE blocked
BEGIN TRY UPDATE dbo.AppAuditEvent SET ActionName = 'Tampered' WHERE AuditEventID = (SELECT MAX(AuditEventID) FROM dbo.AppAuditEvent);
          INSERT #r VALUES ('Audit', 'UPDATE blocked', N'50230', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('Audit', 'UPDATE blocked', N'50230', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY DELETE dbo.AppAuditEvent WHERE AuditEventID = (SELECT MAX(AuditEventID) FROM dbo.AppAuditEvent);
          INSERT #r VALUES ('Audit', 'DELETE of a recent, unarchived row blocked', N'50231', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('Audit', 'DELETE of a recent, unarchived row blocked', N'50231', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY DELETE dbo.AppAuditEvent WHERE AuditEventID = (SELECT MIN(AuditEventID) FROM dbo.AppAuditEvent);
          INSERT #r VALUES ('Audit', 'DELETE of an old but unarchived row blocked', N'50231', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('Audit', 'DELETE of an old but unarchived row blocked', N'50231', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
INSERT #r SELECT 'Audit', 'row count unchanged after blocked UPDATE/DELETE', N'5', CAST(COUNT(*) AS NVARCHAR(10)) FROM dbo.AppAuditEvent;
GO

-- Retention: refused cutoff, then archive with AuditRetentionDays = 365
BEGIN TRY EXEC dbo.usp_Retention_ArchiveAuditEvents @CutoffUtc = '2026-01-01'; INSERT #r VALUES ('Retention', 'cutoff newer than AuditRetentionDays refused', N'50620', N'no error'); END TRY
BEGIN CATCH INSERT #r VALUES ('Retention', 'cutoff newer than AuditRetentionDays refused', N'50620', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY EXEC dbo.usp_AppSettings_Set @SettingKey = 'AuditRetentionDays', @SettingValue = N'100'; INSERT #r VALUES ('Retention', 'AuditRetentionDays < 365 refused by settings', N'50130', N'no error'); END TRY
BEGIN CATCH INSERT #r VALUES ('Retention', 'AuditRetentionDays < 365 refused by settings', N'50130', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
DECLARE @sv TABLE (SettingsVersion BIGINT, Changed BIT, StoredValue NVARCHAR(1000));
INSERT @sv EXEC dbo.usp_AppSettings_Set @SettingKey = 'AuditRetentionDays', @SettingValue = N'365', @Reason = N'smoke';
EXEC dbo.usp_Retention_ArchiveAuditEvents @BatchSize = 100;   -- not INSERT-EXEC: that opens a transaction and the proc refuses (50600)
INSERT #r SELECT TOP (1) 'Retention', 'archive moves the 3 old rows (contiguous prefix)', N'Succeeded/3', CONCAT(Status, '/', RowsAffected)
FROM dbo.AppRetentionRun WHERE JobName = 'ArchiveAuditEvents' ORDER BY RetentionRunID DESC;
INSERT #r SELECT 'Retention', 'live / archive / checkpoints', N'2/3/1',
       CONCAT((SELECT COUNT(*) FROM dbo.AppAuditEvent), '/', (SELECT COUNT(*) FROM archive.AppAuditEventArchive), '/', (SELECT COUNT(*) FROM dbo.AppAuditArchiveCheckpoint));
INSERT #r SELECT 'Retention', 'checkpoint LastRowHash = PrevHash of first live row', N'1',
       CASE WHEN (SELECT TOP (1) LastRowHash FROM dbo.AppAuditArchiveCheckpoint ORDER BY CheckpointID DESC)
               = (SELECT TOP (1) PrevHash FROM dbo.AppAuditEvent ORDER BY AuditEventID) THEN N'1' ELSE N'0' END;
DECLARE @v TABLE (IsValid BIT, RowsChecked BIGINT, FirstBroken BIGINT, Problem VARCHAR(30), FromID BIGINT, ToID BIGINT, HeadID BIGINT, HeadHash BINARY(32), HeadMatches BIT);
INSERT @v EXEC dbo.usp_AppAuditEvent_Verify;
INSERT #r SELECT 'Retention', 'verify after archive (anchored on archive)', N'1/2/1', CONCAT(CAST(IsValid AS INT), '/', RowsChecked, '/', CAST(HeadMatches AS INT)) FROM @v;
DECLARE @old UNIQUEIDENTIFIER = (SELECT TOP (1) EventUUID FROM archive.AppAuditEventArchive ORDER BY AuditEventID);
DECLARE @res TABLE (AuditEventID BIGINT, EventUUID UNIQUEIDENTIFIER, Duplicate BIT, RowHash BINARY(32), ServerReceivedTimeUtc DATETIME2(3));
INSERT @res EXEC dbo.usp_AppAuditEvent_Insert @EventUUID = @old, @ModuleName = 'Smoke', @ActionName = 'OldEvent';
INSERT #r SELECT 'Retention', 're-upload of an archived EventUUID → Duplicate 1', N'1', CAST(CAST(Duplicate AS INT) AS NVARCHAR(10)) FROM @res;
BEGIN TRY DELETE archive.AppAuditEventArchive WHERE 1 = 1; INSERT #r VALUES ('Retention', 'archive table DELETE blocked', N'50232', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('Retention', 'archive table DELETE blocked', N'50232', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
EXEC dbo.usp_Retention_ArchiveDeviceEvents;
INSERT #r SELECT TOP (1) 'Retention', 'usp_Retention_ArchiveDeviceEvents runs (nothing old)', N'Succeeded/0', CONCAT(Status, '/', RowsAffected)
FROM dbo.AppRetentionRun WHERE JobName = 'ArchiveDeviceEvents' ORDER BY RetentionRunID DESC;
GO
PRINT '--- usp_Retention_PurgeBroadcasts (empty run):';
EXEC dbo.usp_Retention_PurgeBroadcasts;
GO

-- Tamper detection (as dbo, trigger temporarily disabled)
DECLARE @id BIGINT = (SELECT MAX(AuditEventID) FROM dbo.AppAuditEvent), @orig VARCHAR(60);
SELECT @orig = ActionName FROM dbo.AppAuditEvent WHERE AuditEventID = @id;
DISABLE TRIGGER dbo.TR_AppAuditEvent_BlockUpdate ON dbo.AppAuditEvent;
UPDATE dbo.AppAuditEvent SET ActionName = 'Tampered' WHERE AuditEventID = @id;
ENABLE TRIGGER dbo.TR_AppAuditEvent_BlockUpdate ON dbo.AppAuditEvent;
DECLARE @v TABLE (IsValid BIT, RowsChecked BIGINT, FirstBroken BIGINT, Problem VARCHAR(30), FromID BIGINT, ToID BIGINT, HeadID BIGINT, HeadHash BINARY(32), HeadMatches BIT);
INSERT @v EXEC dbo.usp_AppAuditEvent_Verify;
INSERT #r SELECT 'Audit', 'modified row detected', N'0/RowHashMismatch/' + CAST(@id AS NVARCHAR(20)), CONCAT(CAST(IsValid AS INT), '/', Problem, '/', FirstBroken) FROM @v;
DISABLE TRIGGER dbo.TR_AppAuditEvent_BlockUpdate ON dbo.AppAuditEvent;
UPDATE dbo.AppAuditEvent SET ActionName = @orig WHERE AuditEventID = @id;
ENABLE TRIGGER dbo.TR_AppAuditEvent_BlockUpdate ON dbo.AppAuditEvent;
DISABLE TRIGGER dbo.TR_AppAuditEvent_GuardDelete ON dbo.AppAuditEvent;
DELETE dbo.AppAuditEvent WHERE AuditEventID = @id;          -- tail truncation
ENABLE TRIGGER dbo.TR_AppAuditEvent_GuardDelete ON dbo.AppAuditEvent;
DELETE @v; INSERT @v EXEC dbo.usp_AppAuditEvent_Verify;
INSERT #r SELECT 'Audit', 'tail truncation detected via head row', N'0/HeadMismatch', CONCAT(CAST(IsValid AS INT), '/', Problem) FROM @v;
GO

-- ===================================================================================== constraints: leave / broadcast / salary / alert
DECLARE @S INT = (SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_S');
DECLARE @CL INT = (SELECT LeaveTypeID FROM dbo.AppLeaveTypeMaster WHERE LeaveTypeCode = 'CL');
DECLARE @PU INT = (SELECT PurposeID FROM dbo.AppLeavePurposeMaster WHERE PurposeCode = 'PERSONAL');
DECLARE @L UNIQUEIDENTIFIER = NEWID();
INSERT dbo.AppLeaveRequest (LeaveRequestID, EmployeeID, LeaveKind, LeaveTypeID, PurposeID, FromDateLocal, ToDateLocal, DayCount, Status, ApplicationDateLocal)
VALUES (@L, @S, 2, @CL, @PU, '2026-12-30', '2027-01-02', 4, 3, '2026-11-18');
INSERT dbo.AppLeaveBalanceLedger (EmployeeID, LeaveTypeID, PeriodYear, Days, EntryType, LeaveRequestID) VALUES (@S, @CL, 2026, -2, 'Debit', @L);
BEGIN TRY INSERT dbo.AppLeaveBalanceLedger (EmployeeID, LeaveTypeID, PeriodYear, Days, EntryType, LeaveRequestID) VALUES (@S, @CL, 2026, -2, 'Debit', @L);
          INSERT #r VALUES ('Leave', 'second Debit for the same request/year refused (no double deduction)', N'2601', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('Leave', 'second Debit for the same request/year refused (no double deduction)', N'2601', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY INSERT dbo.AppLeaveBalanceLedger (EmployeeID, LeaveTypeID, PeriodYear, Days, EntryType, LeaveRequestID) VALUES (@S, @CL, 2027, -2, 'Debit', @L);
          INSERT #r VALUES ('Leave', 'Debit of the next year for a year-spanning leave allowed', N'ok', N'ok'); END TRY
BEGIN CATCH INSERT #r VALUES ('Leave', 'Debit of the next year for a year-spanning leave allowed', N'ok', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY INSERT dbo.AppLeaveBalanceLedger (EmployeeID, LeaveTypeID, PeriodYear, Days, EntryType, LeaveRequestID) VALUES (@S, @CL, 2026, 2, 'Reversal', @L);
          INSERT #r VALUES ('Leave', 'one Reversal allowed', N'ok', N'ok'); END TRY
BEGIN CATCH INSERT #r VALUES ('Leave', 'one Reversal allowed', N'ok', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY INSERT dbo.AppLeaveBalanceLedger (EmployeeID, LeaveTypeID, PeriodYear, Days, EntryType, LeaveRequestID) VALUES (@S, @CL, 2028, 2, 'Debit', @L);
          INSERT #r VALUES ('Leave', 'positive Debit refused (sign CHECK)', N'547', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('Leave', 'positive Debit refused (sign CHECK)', N'547', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY INSERT dbo.AppLeaveRequest (LeaveRequestID, EmployeeID, LeaveKind, LeaveTypeID, PurposeID, FromDateLocal, ToDateLocal, FromTimeLocal, ToTimeLocal, ApplicationDateLocal)
          VALUES (NEWID(), @S, 1, @CL, @PU, '2026-11-20', '2026-11-20', '11:00', '10:00', '2026-11-18');
          INSERT #r VALUES ('Leave', 'short leave with ToTime <= FromTime refused', N'547', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('Leave', 'short leave with ToTime <= FromTime refused', N'547', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
DECLARE @I1 UNIQUEIDENTIFIER = NEWID();
INSERT dbo.AppLeaveApproval (LeaveRequestID, Level, ApproverEmployeeID, Decision, DecisionIntentID) VALUES (@L, 1, @S, 1, @I1);
BEGIN TRY INSERT dbo.AppLeaveApproval (LeaveRequestID, Level, ApproverEmployeeID, Decision, DecisionIntentID) VALUES (@L, 1, @S, 1, NEWID());
          INSERT #r VALUES ('Leave', 'second final decision at the same level refused', N'2601', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('Leave', 'second final decision at the same level refused', N'2601', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY INSERT dbo.AppLeaveApproval (LeaveRequestID, Level, ApproverEmployeeID, Decision, DecisionIntentID) VALUES (@L, 2, @S, 2, NEWID());
          INSERT #r VALUES ('Leave', 'reject without remarks refused', N'547', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('Leave', 'reject without remarks refused', N'547', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
INSERT dbo.AppLeaveAudit (LeaveRequestID, Action, FromStatus, ToStatus) VALUES (@L, 'Approved', 2, 3);
BEGIN TRY DELETE dbo.AppLeaveAudit WHERE LeaveRequestID = @L; INSERT #r VALUES ('Leave', 'AppLeaveAudit DELETE blocked', N'50250', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('Leave', 'AppLeaveAudit DELETE blocked', N'50250', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH

-- broadcast recipient PK
DECLARE @B UNIQUEIDENTIFIER = NEWID();
INSERT dbo.AppBroadcastMaster (BroadcastID, SenderEmployeeID, Title, Body, CategoryID, TargetJson)
VALUES (@B, @S, N'Smoke', N'Body', (SELECT CategoryID FROM dbo.AppBroadcastCategory WHERE Code = 'GENERAL'), N'{"kind":"Employees"}');
INSERT dbo.AppBroadcastRecipient (BroadcastID, EmployeeID) VALUES (@B, @S);
BEGIN TRY INSERT dbo.AppBroadcastRecipient (BroadcastID, EmployeeID) VALUES (@B, @S); INSERT #r VALUES ('Broadcast', 'duplicate recipient refused (PK)', N'2627', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('Broadcast', 'duplicate recipient refused (PK)', N'2627', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY INSERT dbo.AppBroadcastReadReceipt (BroadcastID, EmployeeID) VALUES (@B, (SELECT EmployeeID FROM dbo.AppEmployee WHERE EmployeeCode = N'ZT_X'));
          INSERT #r VALUES ('Broadcast', 'read receipt for a non-recipient refused (FK)', N'547', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('Broadcast', 'read receipt for a non-recipient refused (FK)', N'547', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY INSERT dbo.AppBroadcastDelivery (BroadcastID, EmployeeID, Channel, Status) VALUES (@B, @S, 'push', 4);
          INSERT #r VALUES ('Broadcast', 'DeliveredToApp without DeliveredUtc refused', N'547', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('Broadcast', 'DeliveredToApp without DeliveredUtc refused', N'547', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH

-- salary slip unique month + path rule
INSERT dbo.AppSalarySlip (EmployeeID, SalaryYear, SalaryMonth) VALUES (@S, 2026, 10);
BEGIN TRY INSERT dbo.AppSalarySlip (EmployeeID, SalaryYear, SalaryMonth) VALUES (@S, 2026, 10); INSERT #r VALUES ('Salary', 'second slip for the same employee/month refused', N'2627', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('Salary', 'second slip for the same employee/month refused', N'2627', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY INSERT dbo.AppSalarySlipFileVersion (SalarySlipID, FileReference, FileSha256, SizeBytes)
          VALUES (SCOPE_IDENTITY(), N'..\..\windows\x.pdf', REPLICATE('a', 64), 10);
          INSERT #r VALUES ('Salary', 'traversal FileReference refused', N'547', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('Salary', 'traversal FileReference refused', N'547', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
UPDATE dbo.AppEmployee SET CardNumber = N'ZT-CARD-1' WHERE EmployeeID = @S;
BEGIN TRY UPDATE dbo.AppEmployee SET CardNumber = N'ZT-CARD-1' WHERE EmployeeCode = N'ZT_X'; INSERT #r VALUES ('Salary', 'duplicate CardNumber refused', N'2601', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('Salary', 'duplicate CardNumber refused', N'2601', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH

-- alerts
BEGIN TRY INSERT dbo.AppAlert (AlertType, Severity, DedupKey, Title) VALUES (25, 2, N'smoke:25', N'LeavePendingTooLong');
          INSERT #r VALUES ('Alert', 'AlertType 25 accepted by widened CHECK', N'ok', N'ok'); END TRY
BEGIN CATCH INSERT #r VALUES ('Alert', 'AlertType 25 accepted by widened CHECK', N'ok', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY INSERT dbo.AppAlert (AlertType, Severity, DedupKey, Title) VALUES (31, 2, N'smoke:31', N'x');
          INSERT #r VALUES ('Alert', 'AlertType 31 refused', N'547', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('Alert', 'AlertType 31 refused', N'547', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY EXEC dbo.usp_AppAlert_Raise @AlertType = 19, @Severity = 2, @DedupKey = N'smoke:19', @Title = N'ConnectivityGap';
          INSERT #r VALUES ('Alert', 'usp_AppAlert_Raise accepts AlertType 19 (0008 widened to 1..30)', N'accepted', N'accepted'); END TRY
BEGIN CATCH INSERT #r VALUES ('Alert', 'usp_AppAlert_Raise accepts AlertType 19 (0008 widened to 1..30)', N'accepted', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
DECLARE @al BIGINT = (SELECT AlertID FROM dbo.AppAlert WHERE DedupKey = N'smoke:25');
INSERT dbo.AppAlertResolution (AlertID, FromStatus, ToStatus, Remarks) VALUES (@al, 1, 3, N'smoke');
BEGIN TRY UPDATE dbo.AppAlertResolution SET Remarks = N'x' WHERE AlertID = @al; INSERT #r VALUES ('Alert', 'AppAlertResolution UPDATE blocked', N'50240', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('Alert', 'AppAlertResolution UPDATE blocked', N'50240', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
GO

-- ===================================================================================== database role permissions
CREATE USER zz_app WITHOUT LOGIN;    EXEC sp_addrolemember N'orient_app_role', N'zz_app';
CREATE USER zz_portal WITHOUT LOGIN; EXEC sp_addrolemember N'orient_portal_role', N'zz_portal';
CREATE USER zz_report WITHOUT LOGIN; EXEC sp_addrolemember N'orient_report_role', N'zz_report';
CREATE USER zz_worker WITHOUT LOGIN; EXEC sp_addrolemember N'orient_worker_role', N'zz_worker';
GO
DECLARE @c INT;
EXECUTE AS USER = N'zz_report';
BEGIN TRY SELECT @c = COUNT(CardNumber) FROM dbo.AppEmployee; INSERT #r VALUES ('DbPerm', 'report: SELECT AppEmployee.CardNumber', N'230', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'report: SELECT AppEmployee.CardNumber', N'230', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY SELECT @c = COUNT(DateOfBirthLocal) FROM dbo.AppEmployee; INSERT #r VALUES ('DbPerm', 'report: SELECT AppEmployee.DateOfBirthLocal', N'230', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'report: SELECT AppEmployee.DateOfBirthLocal', N'230', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY SELECT @c = COUNT(*) FROM dbo.AppEmployee; INSERT #r VALUES ('DbPerm', 'report: COUNT(*)/SELECT * AppEmployee (column DENY applies to * as well)', N'230', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'report: COUNT(*)/SELECT * AppEmployee (column DENY applies to * as well)', N'230', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY SELECT @c = COUNT(EmployeeCode) FROM dbo.AppEmployee; INSERT #r VALUES ('DbPerm', 'report: SELECT AppEmployee.EmployeeCode', N'allowed', N'allowed'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'report: SELECT AppEmployee.EmployeeCode', N'allowed', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY SELECT @c = COUNT(*) FROM dbo.AppSalarySlipVerificationAudit; INSERT #r VALUES ('DbPerm', 'report: SELECT AppSalarySlipVerificationAudit', N'229', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'report: SELECT AppSalarySlipVerificationAudit', N'229', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY SELECT @c = COUNT(*) FROM dbo.AppSalarySlipAccessGrant; INSERT #r VALUES ('DbPerm', 'report: SELECT AppSalarySlipAccessGrant', N'229', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'report: SELECT AppSalarySlipAccessGrant', N'229', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY SELECT @c = COUNT(CardNumberRef) FROM dbo.AppSalarySlip; INSERT #r VALUES ('DbPerm', 'report: SELECT AppSalarySlip.CardNumberRef', N'230', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'report: SELECT AppSalarySlip.CardNumberRef', N'230', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY SELECT @c = COUNT(*) FROM dbo.AppAuditEvent; INSERT #r VALUES ('DbPerm', 'report: SELECT AppAuditEvent', N'allowed', N'allowed'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'report: SELECT AppAuditEvent', N'allowed', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY DECLARE @v TABLE (a BIT, b BIGINT, c BIGINT, d VARCHAR(30), e BIGINT, f BIGINT, g BIGINT, h BINARY(32), i BIT); INSERT @v EXEC dbo.usp_AppAuditEvent_Verify;
          INSERT #r VALUES ('DbPerm', 'report: EXEC usp_AppAuditEvent_Verify', N'allowed', N'allowed'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'report: EXEC usp_AppAuditEvent_Verify', N'allowed', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY EXEC dbo.usp_AppAccess_Touch @EmployeeID = 1; INSERT #r VALUES ('DbPerm', 'report: EXEC usp_AppAccess_Touch', N'229', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'report: EXEC usp_AppAccess_Touch', N'229', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
REVERT;
GO
DECLARE @c INT;
EXECUTE AS USER = N'zz_app';
BEGIN TRY SELECT @c = COUNT(*) FROM dbo.fn_AppAccessibleEmployees(1); INSERT #r VALUES ('DbPerm', 'app: SELECT fn_AppAccessibleEmployees', N'allowed', N'allowed'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'app: SELECT fn_AppAccessibleEmployees', N'allowed', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY DECLARE @t TABLE (n INT); INSERT @t EXEC dbo.usp_AppAccess_Touch @EmployeeID = 1; INSERT #r VALUES ('DbPerm', 'app: EXEC usp_AppAccess_Touch', N'allowed', N'allowed'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'app: EXEC usp_AppAccess_Touch', N'allowed', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY DECLARE @res TABLE (a BIGINT, b UNIQUEIDENTIFIER, c BIT, d BINARY(32), e DATETIME2(3));
          INSERT @res EXEC dbo.usp_AppAuditEvent_Insert @ModuleName = 'Smoke', @ActionName = 'AsAppRole';
          INSERT #r VALUES ('DbPerm', 'app: EXEC usp_AppAuditEvent_Insert', N'allowed', N'allowed'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'app: EXEC usp_AppAuditEvent_Insert', N'allowed', CAST(ERROR_NUMBER() AS NVARCHAR(10)) + N' ' + ERROR_MESSAGE()); END CATCH
BEGIN TRY INSERT dbo.AppAuditEvent (EventUUID, ModuleName, ActionName, EventCategory, EventSeverity, EventResult, PrevHash, RowHash)
          VALUES (NEWID(), 'x', 'x', 'Business', 1, 'Success', 0x00, 0x00); INSERT #r VALUES ('DbPerm', 'app: direct INSERT AppAuditEvent', N'229', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'app: direct INSERT AppAuditEvent', N'229', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY UPDATE dbo.AppEmployee SET CardNumber = CardNumber WHERE 1 = 0; INSERT #r VALUES ('DbPerm', 'app: UPDATE AppEmployee.CardNumber', N'230', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'app: UPDATE AppEmployee.CardNumber', N'230', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY UPDATE dbo.AppEmployee SET UpdatedUtc = UpdatedUtc WHERE 1 = 0; INSERT #r VALUES ('DbPerm', 'app: UPDATE AppEmployee.UpdatedUtc', N'allowed', N'allowed'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'app: UPDATE AppEmployee.UpdatedUtc', N'allowed', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY DELETE dbo.AppLeaveBalanceLedger WHERE 1 = 0; INSERT #r VALUES ('DbPerm', 'app: DELETE AppLeaveBalanceLedger', N'229', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'app: DELETE AppLeaveBalanceLedger', N'229', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY EXEC dbo.usp_Retention_ArchiveAuditEvents; INSERT #r VALUES ('DbPerm', 'app: EXEC usp_Retention_ArchiveAuditEvents', N'229', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'app: EXEC usp_Retention_ArchiveAuditEvents', N'229', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY SELECT @c = COUNT(*) FROM archive.AppAuditEventArchive; INSERT #r VALUES ('DbPerm', 'app: SELECT archive.AppAuditEventArchive', N'229', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'app: SELECT archive.AppAuditEventArchive', N'229', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
REVERT;
GO
DECLARE @c INT;
EXECUTE AS USER = N'zz_portal';
BEGIN TRY UPDATE dbo.AppEmployee SET CardNumber = CardNumber WHERE 1 = 0; INSERT #r VALUES ('DbPerm', 'portal: UPDATE AppEmployee.CardNumber', N'allowed', N'allowed'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'portal: UPDATE AppEmployee.CardNumber', N'allowed', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY UPDATE dbo.AppAuditEvent SET ActionName = ActionName WHERE 1 = 0; INSERT #r VALUES ('DbPerm', 'portal: UPDATE AppAuditEvent', N'229', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'portal: UPDATE AppAuditEvent', N'229', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
REVERT;
GO
DECLARE @c INT;
EXECUTE AS USER = N'zz_worker';
BEGIN TRY SELECT @c = COUNT(*) FROM dbo.AppSalarySlipAccessGrant; INSERT #r VALUES ('DbPerm', 'worker: SELECT AppSalarySlipAccessGrant', N'229', N'ALLOWED'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'worker: SELECT AppSalarySlipAccessGrant', N'229', CAST(ERROR_NUMBER() AS NVARCHAR(10))); END CATCH
BEGIN TRY EXEC dbo.usp_Retention_ArchiveDeviceEvents;
          INSERT #r VALUES ('DbPerm', 'worker: EXEC usp_Retention_ArchiveDeviceEvents', N'allowed', N'allowed'); END TRY
BEGIN CATCH INSERT #r VALUES ('DbPerm', 'worker: EXEC usp_Retention_ArchiveDeviceEvents', N'allowed', CAST(ERROR_NUMBER() AS NVARCHAR(10)) + N' ' + ERROR_MESSAGE()); END CATCH
REVERT;
GO
DROP USER zz_app; DROP USER zz_portal; DROP USER zz_report; DROP USER zz_worker;
GO

-- ===================================================================================== result
SELECT ID, Area, Test, Expected, Actual, CASE WHEN Expected = Actual THEN 'PASS' ELSE 'FAIL' END AS Result FROM #r ORDER BY ID;
SELECT COUNT(*) AS Checks, SUM(CASE WHEN Expected = Actual THEN 1 ELSE 0 END) AS Passed,
       SUM(CASE WHEN Expected = Actual THEN 0 ELSE 1 END) AS Failed FROM #r;
GO
