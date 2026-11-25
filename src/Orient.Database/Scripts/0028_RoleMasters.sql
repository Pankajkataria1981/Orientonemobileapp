-- 0028_RoleMasters.sql  —  Ready-made mobile role "masters" that admins assign and then grow over time.
-- These are CUSTOM roles (IsSystem = 0): fully editable, renameable and deletable in Portal -> Roles.
-- Starting permissions are granted ONLY to a master that has no permissions yet (i.e. the moment it is first created),
-- so a later change an administrator makes in the Roles matrix is never overwritten when this script re-runs.
-- Grow a role later by ticking more modules in Portal -> Roles (e.g. add Attendance, then Leave, then Payslip to Driver).
-- Idempotent; safe to re-run. Codes must match Orient.Domain.Permissions / PermissionRegistry.
-- =====================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- 1) Create the master roles (if absent) ------------------------------------------------------------
DECLARE @Masters TABLE (RoleName NVARCHAR(50) PRIMARY KEY, DataScope VARCHAR(10), Description NVARCHAR(300));
INSERT @Masters VALUES
 (N'Driver',       'self', N'Mobile: fuel entry only. Starter role — add Attendance, Leave, Payslip later in Roles.'),
 (N'Office Staff', 'self', N'Mobile: attendance, leave and payslip (no duty / visits / fuel).');

INSERT dbo.AppRole (RoleName, DataScope, Description, IsSystem, IsActive)
SELECT m.RoleName, m.DataScope, m.Description, 0, 1
FROM @Masters AS m
WHERE NOT EXISTS (SELECT 1 FROM dbo.AppRole AS x WHERE x.RoleName = m.RoleName);

-- 2) Starting permissions, applied only to a freshly-created master (no existing grants) --------------
DECLARE @Start TABLE (RoleName NVARCHAR(50), PermissionCode VARCHAR(64), PRIMARY KEY (RoleName, PermissionCode));
INSERT @Start VALUES
 -- Driver: the app gate + create and view own fuel only
 (N'Driver', 'mobile.use'), (N'Driver', 'fuel.create'), (N'Driver', 'fuel.own'),
 -- Office Staff: attendance + leave + payslip
 (N'Office Staff', 'mobile.use'),
 (N'Office Staff', 'attendance.mark'), (N'Office Staff', 'attendance.history'),
 (N'Office Staff', 'leave.apply'), (N'Office Staff', 'leave.own'), (N'Office Staff', 'leave.withdraw'),
 (N'Office Staff', 'salaryslip.own'), (N'Office Staff', 'salaryslip.download'),
 (N'Office Staff', 'broadcast.view');

INSERT dbo.AppRolePermission (RoleID, PermissionID)
SELECT r.RoleID, p.PermissionID
FROM @Start AS s
JOIN dbo.AppRole AS r ON r.RoleName = s.RoleName
JOIN dbo.AppPermission AS p ON p.PermissionCode = s.PermissionCode
WHERE NOT EXISTS (SELECT 1 FROM dbo.AppRolePermission AS existing WHERE existing.RoleID = r.RoleID)  -- only when the role has no grants yet
  AND NOT EXISTS (SELECT 1 FROM dbo.AppRolePermission AS dup WHERE dup.RoleID = r.RoleID AND dup.PermissionID = p.PermissionID);
GO
