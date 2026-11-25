-- =====================================================================================================
-- manual/CreateLogins.sql  —  TEMPLATE. NOT executed by the migration runner (it only runs Scripts/*.sql).
--
-- Creates the four least-privilege SQL logins and maps them to the database roles created by
-- 0016_DbRolesAndPermissions.sql. Run ONCE per server as a sysadmin, AFTER `Orient.Database migrate`.
--
-- BEFORE RUNNING:
--   1. Replace every <<SET_STRONG_PASSWORD>> with a different, randomly generated password
--      (>= 20 characters, e.g. from a password manager). Do NOT commit the edited file.
--   2. Replace OrientFieldForce if the database has another name.
--   3. Store each password only in the protected configuration of the service that uses it
--      (IIS app pool / Windows service environment or DPAPI-protected appsettings), never in source control.
--   4. Prefer Windows authentication (gMSA / service accounts) if the servers are domain joined:
--      CREATE LOGIN [DOMAIN\svc-orient-api] FROM WINDOWS;  and skip the passwords entirely.
-- No login is sysadmin / db_owner at runtime. Migrations are run by a DBA/deployment account, not by these logins.
-- =====================================================================================================

USE master;
GO
IF SUSER_ID(N'orient_api') IS NULL
    CREATE LOGIN orient_api WITH PASSWORD = N'<<SET_STRONG_PASSWORD>>', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF, DEFAULT_DATABASE = OrientFieldForce;
IF SUSER_ID(N'orient_admin') IS NULL
    CREATE LOGIN orient_admin WITH PASSWORD = N'<<SET_STRONG_PASSWORD>>', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF, DEFAULT_DATABASE = OrientFieldForce;
IF SUSER_ID(N'orient_worker') IS NULL
    CREATE LOGIN orient_worker WITH PASSWORD = N'<<SET_STRONG_PASSWORD>>', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF, DEFAULT_DATABASE = OrientFieldForce;
IF SUSER_ID(N'orient_report') IS NULL
    CREATE LOGIN orient_report WITH PASSWORD = N'<<SET_STRONG_PASSWORD>>', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF, DEFAULT_DATABASE = OrientFieldForce;
GO

USE OrientFieldForce;
GO
IF DATABASE_PRINCIPAL_ID(N'orient_api') IS NULL    CREATE USER orient_api    FOR LOGIN orient_api    WITH DEFAULT_SCHEMA = dbo;
IF DATABASE_PRINCIPAL_ID(N'orient_admin') IS NULL  CREATE USER orient_admin  FOR LOGIN orient_admin  WITH DEFAULT_SCHEMA = dbo;
IF DATABASE_PRINCIPAL_ID(N'orient_worker') IS NULL CREATE USER orient_worker FOR LOGIN orient_worker WITH DEFAULT_SCHEMA = dbo;
IF DATABASE_PRINCIPAL_ID(N'orient_report') IS NULL CREATE USER orient_report FOR LOGIN orient_report WITH DEFAULT_SCHEMA = dbo;
GO
-- sp_addrolemember is used for SQL Server 2014 compatibility (ALTER ROLE ... ADD MEMBER also works on 2012+).
EXEC sp_addrolemember N'orient_app_role',    N'orient_api';
EXEC sp_addrolemember N'orient_portal_role', N'orient_admin';
EXEC sp_addrolemember N'orient_worker_role', N'orient_worker';
EXEC sp_addrolemember N'orient_report_role', N'orient_report';
GO

-- Verification: effective permissions of the API user (run as sysadmin)
-- EXECUTE AS USER = N'orient_api';
--   SELECT * FROM fn_my_permissions(N'dbo.AppAuditLog', N'OBJECT');   -- must NOT list INSERT/UPDATE/DELETE
--   EXEC dbo.usp_AppAuditLog_VerifyChain;                              -- works (EXECUTE on schema)
-- REVERT;

-- Password rotation:  ALTER LOGIN orient_api WITH PASSWORD = N'<<SET_STRONG_PASSWORD>>';
