-- =====================================================================================================
-- 0018_ReleaseSignerAndPermissions.sql  —  security review L-05
-- SQL Server 2014 (compatibility level 120). Idempotent.
-- 1. AppAppRelease.SignerCertSha256: SHA-256 of the certificate that signed the uploaded APK (checked against the
--    pinned release certificate by the portal at upload).
-- 2. Publishing mobile app releases is limited to SuperAdmin: the Admin role no longer holds app.release.manage.
--    (An organisation that wants Admins to publish can grant it again on the Roles page; the change is audited.)
-- =====================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF COL_LENGTH(N'dbo.AppAppRelease', N'SignerCertSha256') IS NULL
    ALTER TABLE dbo.AppAppRelease ADD SignerCertSha256 CHAR(64) NULL;
GO

DELETE rp
FROM dbo.AppRolePermission AS rp
JOIN dbo.AppRole AS r ON r.RoleID = rp.RoleID
JOIN dbo.AppPermission AS p ON p.PermissionID = rp.PermissionID
WHERE r.RoleName = N'Admin' AND p.PermissionCode = 'app.release.manage';
GO
