-- =====================================================================================================
-- 0031_FixEmployeeSelfServiceGrants.sql  —  access-control repair
-- SQL Server 2014 (compatibility level 120). Idempotent, safe to re-run.
--
-- Fixes: field employees got HTTP 403 "You do not have permission for this operation." when syncing GPS
-- (POST /tracking/gps-batch requires duty.start) and other mobile actions.
--
-- Cause: 0025_EnterpriseSeed granted the self-service set (duty.start, attendance.mark, fuel.create, ...) to
-- every role holding mobile.use, but its final INSERT was filtered by "JOIN @New" (only permission codes
-- CREATED by that run). On any database where those codes already existed when 0025 ran, the grant was
-- skipped, leaving the Employee role with mobile.use ONLY. Effective permissions are not expanded from
-- mobile.use (see fn_AppEffectivePermissions), so the field-action endpoints then deny the request.
--
-- This script re-applies 0025's intent WITHOUT the @New filter: it grants the self-service set to every
-- role that currently holds mobile.use, but only where the grant is absent (an administrator's deliberate
-- later removal of a specific code is re-added here only because the correct baseline is "mobile role =>
-- self-service"; if you intentionally restrict a role, use a per-user DENY override instead of ungranting).
-- Then it bumps AppUserCredential.AccessVersion for each affected role so phones re-fetch their permission
-- snapshot (and the 30 s server cache is rebuilt) on the next sync.
-- =====================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

DECLARE @SelfService TABLE (PermissionCode VARCHAR(64) PRIMARY KEY);
INSERT @SelfService VALUES
    ('attendance.mark'), ('attendance.history'), ('duty.start'), ('duty.end'), ('duty.history'), ('tracking.own'),
    ('visit.own'), ('visit.create'), ('visit.checkin'), ('visit.checkout'), ('fuel.own'), ('fuel.create'),
    ('leave.apply'), ('leave.own'), ('leave.withdraw'), ('salaryslip.own'), ('salaryslip.download'), ('broadcast.view');

-- Roles that currently hold the mobile.use app gate.
DECLARE @MobileRoles TABLE (RoleID INT PRIMARY KEY);
INSERT @MobileRoles (RoleID)
SELECT DISTINCT r.RoleID
FROM dbo.AppRole AS r
JOIN dbo.AppRolePermission AS rp ON rp.RoleID = r.RoleID
JOIN dbo.AppPermission AS mu ON mu.PermissionID = rp.PermissionID AND mu.PermissionCode = 'mobile.use'
WHERE r.IsActive = 1;

-- Grant each self-service code to each mobile role where it is not already granted.
INSERT dbo.AppRolePermission (RoleID, PermissionID)
SELECT mr.RoleID, p.PermissionID
FROM @MobileRoles AS mr
CROSS JOIN @SelfService AS s
JOIN dbo.AppPermission AS p ON p.PermissionCode = s.PermissionCode
WHERE NOT EXISTS (SELECT 1 FROM dbo.AppRolePermission AS x WHERE x.RoleID = mr.RoleID AND x.PermissionID = p.PermissionID);

-- Invalidate the access snapshot for every holder of an affected role so phones pick the change up.
DECLARE @RoleID INT;
DECLARE role_cur CURSOR LOCAL FAST_FORWARD FOR SELECT RoleID FROM @MobileRoles;
OPEN role_cur;
FETCH NEXT FROM role_cur INTO @RoleID;
WHILE @@FETCH_STATUS = 0
BEGIN
    EXEC dbo.usp_AppAccess_Touch @RoleID = @RoleID;
    FETCH NEXT FROM role_cur INTO @RoleID;
END
CLOSE role_cur;
DEALLOCATE role_cur;
GO
