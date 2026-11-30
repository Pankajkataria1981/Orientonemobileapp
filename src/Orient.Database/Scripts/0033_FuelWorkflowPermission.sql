-- =====================================================================================================
-- 0033_FuelWorkflowPermission.sql  —  register the fuel.workflow.manage permission
-- SQL Server 2014 (compat 120). Idempotent, safe to re-run.
--
-- 0032 added the fuel-workflow tables but not the permission that gates the Admin "Fuel Workflow" page.
-- Permissions live in dbo.AppPermission (seeded by 0015 from a fixed list); a code missing there is held by
-- nobody, so the menu item is hidden. Register it and grant it to the all-access roles (same policy as 0015:
-- SuperAdmin + Admin get everything). Other roles can be granted it in Portal -> User Roles & Permissions.
-- =====================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF NOT EXISTS (SELECT 1 FROM dbo.AppPermission WHERE PermissionCode = 'fuel.workflow.manage')
    INSERT dbo.AppPermission (PermissionCode, Category, Description)
    VALUES ('fuel.workflow.manage', N'Fuel', N'Configure the fuel capture workflow (steps, order, mandatory) at Global/Role/User scope');
GO

INSERT dbo.AppRolePermission (RoleID, PermissionID)
SELECT r.RoleID, p.PermissionID
FROM dbo.AppRole AS r
CROSS JOIN dbo.AppPermission AS p
WHERE p.PermissionCode = 'fuel.workflow.manage'
  AND r.RoleName IN (N'SuperAdmin', N'Admin')
  AND NOT EXISTS (SELECT 1 FROM dbo.AppRolePermission AS rp WHERE rp.RoleID = r.RoleID AND rp.PermissionID = p.PermissionID);
GO
