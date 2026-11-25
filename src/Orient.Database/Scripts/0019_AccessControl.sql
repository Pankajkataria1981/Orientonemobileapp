-- =====================================================================================================
-- 0019_AccessControl.sql  —  Enterprise module M1: permission registry metadata, user overrides, data scope
-- (units, scope override, extra departments/units), access version, device permission snapshot,
-- effective-permission / accessible-employee functions and procedures.
-- Table script (apply once). SQL Server 2014 (compatibility level 120). Idempotent: safe to re-run.
-- Binding design: docs/ENTERPRISE_MODULES_DESIGN.md §1. Conventions: docs/ARCHITECTURE.md §4 (UTC DATETIME2(3)).
-- Seeds (permission metadata, default role grants) are in 0025_EnterpriseSeed.sql; DB grants in 0026.
--
-- Precedence (§1.2): effective = (grants of ACTIVE roles ∪ unexpired 'G' overrides) − unexpired 'D' overrides.
-- An explicit deny always wins (also over SuperAdmin). Inactive employees have no permissions.
-- Data scope (§1.3): AppUserDataScope.DataScope if set, else the broadest scope of the active roles
-- (all > dept > team > self), else 'self'.
-- Modules here are created once (DROP + CREATE guarded); a later change needs a new numbered migration.
-- Error numbers 50140-50149.
-- =====================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- ---------------------------------------------------------------- AppPermission metadata (§1)
IF COL_LENGTH(N'dbo.AppPermission', N'DisplayName') IS NULL
    ALTER TABLE dbo.AppPermission ADD DisplayName VARCHAR(64) NULL;          -- spec name, e.g. Attendance.Mark
IF COL_LENGTH(N'dbo.AppPermission', N'Module') IS NULL
    ALTER TABLE dbo.AppPermission ADD Module NVARCHAR(50) NULL;
IF COL_LENGTH(N'dbo.AppPermission', N'ActionName') IS NULL
    ALTER TABLE dbo.AppPermission ADD ActionName VARCHAR(20) NULL;
IF COL_LENGTH(N'dbo.AppPermission', N'IsSensitive') IS NULL
    ALTER TABLE dbo.AppPermission ADD IsSensitive BIT NOT NULL CONSTRAINT DF_AppPermission_IsSensitive DEFAULT (0);
IF COL_LENGTH(N'dbo.AppPermission', N'IsMobileFeature') IS NULL
    ALTER TABLE dbo.AppPermission ADD IsMobileFeature BIT NOT NULL CONSTRAINT DF_AppPermission_IsMobileFeature DEFAULT (0);
IF COL_LENGTH(N'dbo.AppPermission', N'SortOrder') IS NULL
    ALTER TABLE dbo.AppPermission ADD SortOrder INT NOT NULL CONSTRAINT DF_AppPermission_SortOrder DEFAULT (0);
GO
IF OBJECT_ID(N'dbo.CK_AppPermission_ActionName', N'C') IS NULL
    ALTER TABLE dbo.AppPermission ADD CONSTRAINT CK_AppPermission_ActionName CHECK
        (ActionName IS NULL OR ActionName IN ('View', 'Create', 'Edit', 'Submit', 'Approve', 'Reject', 'Download', 'Export',
                                              'Delete', 'Configure', 'Administer'));
GO

-- ---------------------------------------------------------------- Units (§1.3)
IF OBJECT_ID(N'dbo.AppUnit', N'U') IS NULL
CREATE TABLE dbo.AppUnit
(
    UnitID              INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppUnit PRIMARY KEY,
    UnitCode            NVARCHAR(30)   NOT NULL,
    UnitName            NVARCHAR(150)  NOT NULL,
    UnitNameHindi       NVARCHAR(150)  NULL,
    DepartmentID        INT            NULL CONSTRAINT FK_AppUnit_AppDepartment REFERENCES dbo.AppDepartment (DepartmentID),
    IsActive            BIT            NOT NULL CONSTRAINT DF_AppUnit_IsActive DEFAULT (1),
    CreatedUtc          DATETIME2(3)   NOT NULL CONSTRAINT DF_AppUnit_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    CreatedByEmployeeID INT            NULL CONSTRAINT FK_AppUnit_AppEmployee_Creator REFERENCES dbo.AppEmployee (EmployeeID),
    UpdatedUtc          DATETIME2(3)   NULL,
    UpdatedByEmployeeID INT            NULL CONSTRAINT FK_AppUnit_AppEmployee_Updater REFERENCES dbo.AppEmployee (EmployeeID),
    CONSTRAINT UX_AppUnit_UnitCode UNIQUE (UnitCode)
);
GO

IF COL_LENGTH(N'dbo.AppEmployee', N'UnitID') IS NULL
    ALTER TABLE dbo.AppEmployee ADD UnitID INT NULL;
GO
IF OBJECT_ID(N'dbo.FK_AppEmployee_AppUnit', N'F') IS NULL
    ALTER TABLE dbo.AppEmployee ADD CONSTRAINT FK_AppEmployee_AppUnit FOREIGN KEY (UnitID) REFERENCES dbo.AppUnit (UnitID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppEmployee_UnitID' AND object_id = OBJECT_ID(N'dbo.AppEmployee'))
    CREATE NONCLUSTERED INDEX IX_AppEmployee_UnitID ON dbo.AppEmployee (UnitID) INCLUDE (IsActive) WHERE UnitID IS NOT NULL;
GO

-- ---------------------------------------------------------------- Per-user data scope override (§1.3)
IF OBJECT_ID(N'dbo.AppUserDataScope', N'U') IS NULL
CREATE TABLE dbo.AppUserDataScope
(
    EmployeeID          INT            NOT NULL CONSTRAINT PK_AppUserDataScope PRIMARY KEY
                                                CONSTRAINT FK_AppUserDataScope_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    DataScope           VARCHAR(10)    NULL,     -- NULL = use the broadest scope of the active roles
    Reason              NVARCHAR(500)  NULL,
    UpdatedByEmployeeID INT            NULL CONSTRAINT FK_AppUserDataScope_AppEmployee_Updater REFERENCES dbo.AppEmployee (EmployeeID),
    UpdatedUtc          DATETIME2(3)   NOT NULL CONSTRAINT DF_AppUserDataScope_UpdatedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_AppUserDataScope_DataScope CHECK (DataScope IS NULL OR DataScope IN ('all', 'dept', 'team', 'self'))
);
GO

-- Extra departments ('D') / units ('U') a user may see (dept and team scopes). ScopeID is polymorphic (no FK).
IF OBJECT_ID(N'dbo.AppUserScopeAssignment', N'U') IS NULL
CREATE TABLE dbo.AppUserScopeAssignment
(
    EmployeeID          INT            NOT NULL CONSTRAINT FK_AppUserScopeAssignment_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    ScopeType           CHAR(1)        NOT NULL,  -- D = DepartmentID, U = UnitID
    ScopeID             INT            NOT NULL,
    Reason              NVARCHAR(500)  NULL,
    CreatedByEmployeeID INT            NULL CONSTRAINT FK_AppUserScopeAssignment_AppEmployee_Creator REFERENCES dbo.AppEmployee (EmployeeID),
    CreatedUtc          DATETIME2(3)   NOT NULL CONSTRAINT DF_AppUserScopeAssignment_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT PK_AppUserScopeAssignment PRIMARY KEY (EmployeeID, ScopeType, ScopeID),
    CONSTRAINT CK_AppUserScopeAssignment_ScopeType CHECK (ScopeType IN ('D', 'U'))
);
GO

-- ---------------------------------------------------------------- Per-user permission overrides (§1.2)
IF OBJECT_ID(N'dbo.AppUserPermissionOverride', N'U') IS NULL
CREATE TABLE dbo.AppUserPermissionOverride
(
    EmployeeID          INT            NOT NULL CONSTRAINT FK_AppUserPermissionOverride_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    PermissionID        INT            NOT NULL CONSTRAINT FK_AppUserPermissionOverride_AppPermission REFERENCES dbo.AppPermission (PermissionID),
    Effect              CHAR(1)        NOT NULL,  -- G = grant, D = deny (deny always wins)
    ExpiresUtc          DATETIME2(3)   NULL,
    Reason              NVARCHAR(500)  NOT NULL,
    CreatedByEmployeeID INT            NULL CONSTRAINT FK_AppUserPermissionOverride_AppEmployee_Creator REFERENCES dbo.AppEmployee (EmployeeID),
    CreatedUtc          DATETIME2(3)   NOT NULL CONSTRAINT DF_AppUserPermissionOverride_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT PK_AppUserPermissionOverride PRIMARY KEY (EmployeeID, PermissionID),
    CONSTRAINT CK_AppUserPermissionOverride_Effect CHECK (Effect IN ('G', 'D')),
    CONSTRAINT CK_AppUserPermissionOverride_Reason CHECK (LEN(Reason) > 0)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppUserPermissionOverride_PermissionID' AND object_id = OBJECT_ID(N'dbo.AppUserPermissionOverride'))
    CREATE NONCLUSTERED INDEX IX_AppUserPermissionOverride_PermissionID ON dbo.AppUserPermissionOverride (PermissionID) INCLUDE (Effect, ExpiresUtc);
GO

-- ---------------------------------------------------------------- Access version (§1.4)
IF COL_LENGTH(N'dbo.AppUserCredential', N'AccessVersion') IS NULL
    ALTER TABLE dbo.AppUserCredential ADD AccessVersion INT NOT NULL CONSTRAINT DF_AppUserCredential_AccessVersion DEFAULT (1);
GO
IF OBJECT_ID(N'dbo.CK_AppUserCredential_AccessVersion', N'C') IS NULL
    ALTER TABLE dbo.AppUserCredential ADD CONSTRAINT CK_AppUserCredential_AccessVersion CHECK (AccessVersion >= 1);
GO

-- What each phone last downloaded (investigation aid). MenuJson is opaque to SQL (no JSON functions on 2014).
IF OBJECT_ID(N'dbo.AppDevicePermissionSnapshot', N'U') IS NULL
CREATE TABLE dbo.AppDevicePermissionSnapshot
(
    EmployeeID      INT              NOT NULL CONSTRAINT FK_AppDevicePermissionSnapshot_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    DeviceID        UNIQUEIDENTIFIER NOT NULL CONSTRAINT FK_AppDevicePermissionSnapshot_AppDeviceRegistration REFERENCES dbo.AppDeviceRegistration (DeviceID),
    AccessVersion   INT              NOT NULL,
    PermissionsHash CHAR(64)         NOT NULL,   -- lower-hex SHA-256 of the sorted permission list
    MenuJson        NVARCHAR(MAX)    NULL,
    DownloadedUtc   DATETIME2(3)     NOT NULL CONSTRAINT DF_AppDevicePermissionSnapshot_DownloadedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT PK_AppDevicePermissionSnapshot PRIMARY KEY (EmployeeID, DeviceID),
    CONSTRAINT CK_AppDevicePermissionSnapshot_PermissionsHash CHECK (LEN(PermissionsHash) = 64 AND PermissionsHash COLLATE Latin1_General_BIN NOT LIKE '%[^0-9a-f]%')
);
GO

-- =====================================================================================================
-- Functions and procedures
-- =====================================================================================================

-- Effective data scope of an ACTIVE employee (no row for unknown/inactive employees).
-- Columns: EmployeeID INT, DepartmentID INT NULL, UnitID INT NULL, DataScope VARCHAR(10), ScopeSource VARCHAR(10) ('User'|'Role'|'Default')
IF OBJECT_ID(N'dbo.fn_AppUserEffectiveDataScope', N'IF') IS NOT NULL DROP FUNCTION dbo.fn_AppUserEffectiveDataScope;
GO
CREATE FUNCTION dbo.fn_AppUserEffectiveDataScope (@EmployeeID INT)
RETURNS TABLE
AS
RETURN
    SELECT e.EmployeeID, e.DepartmentID, e.UnitID,
           CAST(COALESCE(ds.DataScope, rs.DataScope, 'self') AS VARCHAR(10)) AS DataScope,
           CAST(CASE WHEN ds.DataScope IS NOT NULL THEN 'User' WHEN rs.DataScope IS NOT NULL THEN 'Role' ELSE 'Default' END AS VARCHAR(10)) AS ScopeSource
    FROM dbo.AppEmployee AS e
    LEFT JOIN dbo.AppUserDataScope AS ds ON ds.EmployeeID = e.EmployeeID
    OUTER APPLY (SELECT TOP (1) r.DataScope
                 FROM dbo.AppUserRole AS ur
                 JOIN dbo.AppRole AS r ON r.RoleID = ur.RoleID AND r.IsActive = 1
                 WHERE ur.EmployeeID = e.EmployeeID
                 ORDER BY CASE r.DataScope WHEN 'all' THEN 1 WHEN 'dept' THEN 2 WHEN 'team' THEN 3 ELSE 4 END) AS rs
    WHERE e.EmployeeID = @EmployeeID AND e.IsActive = 1;
GO

-- Single source of truth for "which employees may @ViewerEmployeeID see" (§1.3). Returns distinct EmployeeID.
--   all  → everyone;  dept → own department ∪ assigned departments ∪ employees of assigned units ∪ self;
--   team → whole reporting hierarchy below the viewer ∪ assigned departments/units ∪ self;  self → self.
-- Inactive / unknown viewer → empty set (deny by default).
-- Hierarchy depth: the recursive CTE stops at depth 100 (t.Depth < 100). The default MAXRECURSION (100) cannot be
-- changed inside a function (OPTION is not allowed in an inline TVF), so the depth limit keeps it below the limit and
-- also terminates manager cycles (A→B→A). Reporting chains deeper than 100 levels are not supported.
IF OBJECT_ID(N'dbo.fn_AppAccessibleEmployees', N'IF') IS NOT NULL DROP FUNCTION dbo.fn_AppAccessibleEmployees;
GO
CREATE FUNCTION dbo.fn_AppAccessibleEmployees (@ViewerEmployeeID INT)
RETURNS TABLE
AS
RETURN
    WITH v AS
    (
        SELECT s.EmployeeID, s.DepartmentID, s.DataScope
        FROM dbo.fn_AppUserEffectiveDataScope(@ViewerEmployeeID) AS s
    ),
    team AS
    (
        SELECT e.EmployeeID, 1 AS Depth
        FROM dbo.AppEmployee AS e
        JOIN v ON v.DataScope = 'team' AND e.ManagerEmployeeID = v.EmployeeID
        UNION ALL
        SELECT e.EmployeeID, t.Depth + 1
        FROM dbo.AppEmployee AS e
        JOIN team AS t ON e.ManagerEmployeeID = t.EmployeeID
        WHERE t.Depth < 100
    )
    SELECT v.EmployeeID FROM v
    UNION
    SELECT e.EmployeeID FROM dbo.AppEmployee AS e JOIN v ON v.DataScope = 'all'
    UNION
    SELECT e.EmployeeID FROM dbo.AppEmployee AS e JOIN v ON v.DataScope = 'dept' AND e.DepartmentID = v.DepartmentID
    UNION
    SELECT e.EmployeeID
    FROM v
    JOIN dbo.AppUserScopeAssignment AS a ON a.EmployeeID = v.EmployeeID AND v.DataScope IN ('dept', 'team')
    JOIN dbo.AppEmployee AS e ON (a.ScopeType = 'D' AND e.DepartmentID = a.ScopeID) OR (a.ScopeType = 'U' AND e.UnitID = a.ScopeID)
    UNION
    SELECT t.EmployeeID FROM team AS t;
GO

-- Effective permissions of an employee (§1.2). Columns: PermissionID INT, PermissionCode VARCHAR(64).
IF OBJECT_ID(N'dbo.fn_AppEffectivePermissions', N'IF') IS NOT NULL DROP FUNCTION dbo.fn_AppEffectivePermissions;
GO
CREATE FUNCTION dbo.fn_AppEffectivePermissions (@EmployeeID INT)
RETURNS TABLE
AS
RETURN
    SELECT p.PermissionID, p.PermissionCode
    FROM dbo.AppPermission AS p
    WHERE EXISTS (SELECT 1 FROM dbo.AppEmployee AS e WHERE e.EmployeeID = @EmployeeID AND e.IsActive = 1)
      AND (   EXISTS (SELECT 1
                      FROM dbo.AppUserRole AS ur
                      JOIN dbo.AppRole AS r ON r.RoleID = ur.RoleID AND r.IsActive = 1
                      JOIN dbo.AppRolePermission AS rp ON rp.RoleID = r.RoleID
                      WHERE ur.EmployeeID = @EmployeeID AND rp.PermissionID = p.PermissionID)
           OR EXISTS (SELECT 1 FROM dbo.AppUserPermissionOverride AS g
                      WHERE g.EmployeeID = @EmployeeID AND g.PermissionID = p.PermissionID AND g.Effect = 'G'
                        AND (g.ExpiresUtc IS NULL OR g.ExpiresUtc > SYSUTCDATETIME())))
      AND NOT EXISTS (SELECT 1 FROM dbo.AppUserPermissionOverride AS d
                      WHERE d.EmployeeID = @EmployeeID AND d.PermissionID = p.PermissionID AND d.Effect = 'D'
                        AND (d.ExpiresUtc IS NULL OR d.ExpiresUtc > SYSUTCDATETIME()));
GO

IF OBJECT_ID(N'dbo.usp_AppAccess_GetEffective', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_AppAccess_GetEffective;
GO
/* Effective access of one employee (used by IPermissionResolver).
   RS1 (0..n rows, ordered by code): PermissionID INT, PermissionCode VARCHAR(64)   — empty for unknown/inactive employees
   RS2 (exactly 1 row): EmployeeID INT, IsActive BIT (0 when unknown), DataScope VARCHAR(10) NULL (NULL when inactive/unknown),
                        ScopeSource VARCHAR(10) NULL, AccessVersion INT NULL (NULL when no credential row) */
CREATE PROCEDURE dbo.usp_AppAccess_GetEffective
    @EmployeeID INT
AS
BEGIN
    SET NOCOUNT ON;
    IF @EmployeeID IS NULL THROW 50140, N'usp_AppAccess_GetEffective: @EmployeeID is required.', 1;

    SELECT f.PermissionID, f.PermissionCode
    FROM dbo.fn_AppEffectivePermissions(@EmployeeID) AS f
    ORDER BY f.PermissionCode;

    SELECT @EmployeeID AS EmployeeID,
           CAST(ISNULL((SELECT e.IsActive FROM dbo.AppEmployee AS e WHERE e.EmployeeID = @EmployeeID), 0) AS BIT) AS IsActive,
           s.DataScope, s.ScopeSource,
           (SELECT c.AccessVersion FROM dbo.AppUserCredential AS c WHERE c.EmployeeID = @EmployeeID) AS AccessVersion
    FROM (SELECT 1 AS One) AS x
    LEFT JOIN dbo.fn_AppUserEffectiveDataScope(@EmployeeID) AS s ON 1 = 1;
END;
GO

IF OBJECT_ID(N'dbo.usp_AppAccess_Touch', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_AppAccess_Touch;
GO
/* Increments AppUserCredential.AccessVersion for @EmployeeID, or for every holder of @RoleID (both may be given).
   Call after every change of roles, role permissions, overrides, data scope / assignments, department / unit /
   manager, IsActive. Joins a caller transaction when there is one.
   Result set (1 row): RowsAffected INT */
CREATE PROCEDURE dbo.usp_AppAccess_Touch
    @EmployeeID INT = NULL,
    @RoleID     INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF @EmployeeID IS NULL AND @RoleID IS NULL
        THROW 50141, N'usp_AppAccess_Touch: @EmployeeID or @RoleID is required.', 1;

    UPDATE c
       SET c.AccessVersion = CASE WHEN c.AccessVersion >= 2147483646 THEN 1 ELSE c.AccessVersion + 1 END,
           c.UpdatedUtc    = SYSUTCDATETIME()
    FROM dbo.AppUserCredential AS c
    WHERE c.EmployeeID = @EmployeeID
       OR (@RoleID IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.AppUserRole AS ur WHERE ur.RoleID = @RoleID AND ur.EmployeeID = c.EmployeeID));

    SELECT @@ROWCOUNT AS RowsAffected;
END;
GO
