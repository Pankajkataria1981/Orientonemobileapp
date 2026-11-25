-- =====================================================================================================
-- 0027_SupervisorMobileAccess.sql  —  enterprise modules follow-up
-- SQL Server 2014 (compatibility level 120). Idempotent, runs once.
-- The mobile login now requires the EFFECTIVE permission mobile.use (in addition to AppUserCredential.IsMobileUser),
-- so a deny override really blocks the app. Managers must be able to approve leave and send team broadcasts from the
-- phone, so the Supervisor and HRManager roles (which hold mobile features such as leave approval and broadcasts)
-- receive the app gate mobile.use ONLY (no self-service features: a field manager who
-- also marks attendance, applies for leave etc. holds the Employee role as well — roles are additive).
-- Granted only if absent; an administrator's later removal is respected because the script runs once.
-- =====================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

INSERT dbo.AppRolePermission (RoleID, PermissionID)
SELECT r.RoleID, p.PermissionID
FROM dbo.AppRole AS r
JOIN dbo.AppPermission AS p ON p.PermissionCode = 'mobile.use'
WHERE r.RoleName IN (N'Supervisor', N'HRManager')
  AND NOT EXISTS (SELECT 1 FROM dbo.AppRolePermission AS x WHERE x.RoleID = r.RoleID AND x.PermissionID = p.PermissionID);

DECLARE @RoleID INT = (SELECT RoleID FROM dbo.AppRole WHERE RoleName = N'Supervisor');
IF @RoleID IS NOT NULL EXEC dbo.usp_AppAccess_Touch @RoleID = @RoleID;
SET @RoleID = (SELECT RoleID FROM dbo.AppRole WHERE RoleName = N'HRManager');
IF @RoleID IS NOT NULL EXEC dbo.usp_AppAccess_Touch @RoleID = @RoleID;
GO
