-- =====================================================================================================
-- 0001_Security.sql  —  Organisation & security tables
-- Orient Smart Field Force. SQL Server 2014 (compatibility level 120). Idempotent: safe to re-run.
-- Conventions: docs/ARCHITECTURE.md §4. All timestamps UTC DATETIME2(3). Enum values from Orient.Domain/Enums.cs.
-- =====================================================================================================

-- Runner bookkeeping table (the runner also creates it before applying the first script).
-- Procedures/views/filtered indexes require these; set explicitly so the script is safe in sqlcmd/SSMS too.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.AppSchemaVersion', N'U') IS NULL
CREATE TABLE dbo.AppSchemaVersion
(
    SchemaVersionID INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppSchemaVersion PRIMARY KEY,
    ScriptName      NVARCHAR(260)     NOT NULL,
    Checksum        CHAR(64)          NOT NULL,
    AppliedUtc      DATETIME2(3)      NOT NULL CONSTRAINT DF_AppSchemaVersion_AppliedUtc DEFAULT (SYSUTCDATETIME()),
    AppliedBy       NVARCHAR(128)     NOT NULL CONSTRAINT DF_AppSchemaVersion_AppliedBy DEFAULT (SUSER_SNAME()),
    ApplyCount      INT               NOT NULL CONSTRAINT DF_AppSchemaVersion_ApplyCount DEFAULT (1),
    ExecutionMs     INT               NULL,
    CONSTRAINT UX_AppSchemaVersion_ScriptName UNIQUE (ScriptName)
);
GO

-- ---------------------------------------------------------------- Company profile (single row)
IF OBJECT_ID(N'dbo.AppCompanyProfile', N'U') IS NULL
CREATE TABLE dbo.AppCompanyProfile
(
    CompanyProfileID    TINYINT        NOT NULL CONSTRAINT PK_AppCompanyProfile PRIMARY KEY
                                                CONSTRAINT DF_AppCompanyProfile_CompanyProfileID DEFAULT (1),
    CompanyName         NVARCHAR(200)  NOT NULL,
    CompanyNameHindi    NVARCHAR(200)  NULL,
    Tagline             NVARCHAR(300)  NULL,
    Address             NVARCHAR(500)  NULL,
    Phone               NVARCHAR(50)   NULL,
    Email               NVARCHAR(256)  NULL,
    Website             NVARCHAR(256)  NULL,
    SupportContact      NVARCHAR(300)  NULL,
    LogoPath            NVARCHAR(400)  NULL,     -- relative path inside the evidence store (never a blob)
    LogoSha256          CHAR(64)       NULL,
    LogoContentType     VARCHAR(100)   NULL,
    UpdatedUtc          DATETIME2(3)   NOT NULL CONSTRAINT DF_AppCompanyProfile_UpdatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedByEmployeeID INT            NULL,
    CONSTRAINT CK_AppCompanyProfile_SingleRow CHECK (CompanyProfileID = 1)
);
GO

-- ---------------------------------------------------------------- Departments
IF OBJECT_ID(N'dbo.AppDepartment', N'U') IS NULL
CREATE TABLE dbo.AppDepartment
(
    DepartmentID        INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppDepartment PRIMARY KEY,
    DepartmentCode      NVARCHAR(30)   NOT NULL,
    DepartmentName      NVARCHAR(150)  NOT NULL,
    DepartmentNameHindi NVARCHAR(150)  NULL,
    ParentDepartmentID  INT            NULL CONSTRAINT FK_AppDepartment_AppDepartment REFERENCES dbo.AppDepartment (DepartmentID),
    HeadEmployeeID      INT            NULL,
    IsActive            BIT            NOT NULL CONSTRAINT DF_AppDepartment_IsActive DEFAULT (1),
    CreatedUtc          DATETIME2(3)   NOT NULL CONSTRAINT DF_AppDepartment_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedUtc          DATETIME2(3)   NULL,
    CONSTRAINT UX_AppDepartment_DepartmentCode UNIQUE (DepartmentCode)
);
GO

-- ---------------------------------------------------------------- Reporting locations (geofences)
-- LocationType uses AttendanceCategory values: 1 Office, 2 ReportingPlace, 5 Site.
IF OBJECT_ID(N'dbo.AppReportingLocation', N'U') IS NULL
CREATE TABLE dbo.AppReportingLocation
(
    ReportingLocationID INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppReportingLocation PRIMARY KEY,
    LocationCode        NVARCHAR(30)   NOT NULL,
    LocationName        NVARCHAR(150)  NOT NULL,
    LocationNameHindi   NVARCHAR(150)  NULL,
    LocationType        TINYINT        NOT NULL CONSTRAINT DF_AppReportingLocation_LocationType DEFAULT (1),
    Address             NVARCHAR(500)  NULL,
    Latitude            DECIMAL(9,6)   NOT NULL,
    Longitude           DECIMAL(9,6)   NOT NULL,
    RadiusMeters        INT            NOT NULL CONSTRAINT DF_AppReportingLocation_RadiusMeters DEFAULT (200),
    DepartmentID        INT            NULL CONSTRAINT FK_AppReportingLocation_AppDepartment REFERENCES dbo.AppDepartment (DepartmentID),
    IsActive            BIT            NOT NULL CONSTRAINT DF_AppReportingLocation_IsActive DEFAULT (1),
    CreatedUtc          DATETIME2(3)   NOT NULL CONSTRAINT DF_AppReportingLocation_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedUtc          DATETIME2(3)   NULL,
    CONSTRAINT UX_AppReportingLocation_LocationCode UNIQUE (LocationCode),
    CONSTRAINT CK_AppReportingLocation_LocationType CHECK (LocationType IN (1, 2, 5)),
    CONSTRAINT CK_AppReportingLocation_Latitude CHECK (Latitude BETWEEN -90 AND 90),
    CONSTRAINT CK_AppReportingLocation_Longitude CHECK (Longitude BETWEEN -180 AND 180),
    CONSTRAINT CK_AppReportingLocation_RadiusMeters CHECK (RadiusMeters BETWEEN 10 AND 10000)
);
GO

-- ---------------------------------------------------------------- Employees
IF OBJECT_ID(N'dbo.AppEmployee', N'U') IS NULL
CREATE TABLE dbo.AppEmployee
(
    EmployeeID              INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppEmployee PRIMARY KEY,
    EmployeeCode            NVARCHAR(30)   NOT NULL,
    FullName                NVARCHAR(150)  NOT NULL,
    FullNameHindi           NVARCHAR(150)  NULL,
    DepartmentID            INT            NULL CONSTRAINT FK_AppEmployee_AppDepartment REFERENCES dbo.AppDepartment (DepartmentID),
    Designation             NVARCHAR(100)  NULL,
    Mobile                  NVARCHAR(20)   NULL,
    Email                   NVARCHAR(256)  NULL,
    ManagerEmployeeID       INT            NULL CONSTRAINT FK_AppEmployee_AppEmployee_Manager REFERENCES dbo.AppEmployee (EmployeeID),
    PreferredLanguage       VARCHAR(10)    NOT NULL CONSTRAINT DF_AppEmployee_PreferredLanguage DEFAULT ('en'),
    IsFieldEmployee         BIT            NOT NULL CONSTRAINT DF_AppEmployee_IsFieldEmployee DEFAULT (1),
    IsActive                BIT            NOT NULL CONSTRAINT DF_AppEmployee_IsActive DEFAULT (1),
    DateOfJoiningLocal      DATE           NULL,
    ReferencePhotoPath      NVARCHAR(400)  NULL,     -- relative evidence-store path; binary never in SQL
    ReferencePhotoSha256    CHAR(64)       NULL,
    ReferencePhotoUpdatedUtc DATETIME2(3)  NULL,
    CreatedUtc              DATETIME2(3)   NOT NULL CONSTRAINT DF_AppEmployee_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    CreatedByEmployeeID     INT            NULL,
    UpdatedUtc              DATETIME2(3)   NULL,
    UpdatedByEmployeeID     INT            NULL,
    DeactivatedUtc          DATETIME2(3)   NULL,
    CONSTRAINT CK_AppEmployee_PreferredLanguage CHECK (PreferredLanguage IN ('en', 'hi')),
    CONSTRAINT CK_AppEmployee_NotOwnManager CHECK (ManagerEmployeeID IS NULL OR ManagerEmployeeID <> EmployeeID)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppEmployee_EmployeeCode' AND object_id = OBJECT_ID(N'dbo.AppEmployee'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_AppEmployee_EmployeeCode ON dbo.AppEmployee (EmployeeCode)
        INCLUDE (FullName, DepartmentID, IsActive, PreferredLanguage);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppEmployee_ManagerEmployeeID' AND object_id = OBJECT_ID(N'dbo.AppEmployee'))
    CREATE NONCLUSTERED INDEX IX_AppEmployee_ManagerEmployeeID ON dbo.AppEmployee (ManagerEmployeeID) INCLUDE (IsActive) WHERE ManagerEmployeeID IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppEmployee_DepartmentID_IsActive' AND object_id = OBJECT_ID(N'dbo.AppEmployee'))
    CREATE NONCLUSTERED INDEX IX_AppEmployee_DepartmentID_IsActive ON dbo.AppEmployee (DepartmentID, IsActive) INCLUDE (IsFieldEmployee, EmployeeCode, FullName);
GO

-- Deferred FKs (tables created before AppEmployee)
IF OBJECT_ID(N'dbo.FK_AppCompanyProfile_AppEmployee', N'F') IS NULL
    ALTER TABLE dbo.AppCompanyProfile ADD CONSTRAINT FK_AppCompanyProfile_AppEmployee FOREIGN KEY (UpdatedByEmployeeID) REFERENCES dbo.AppEmployee (EmployeeID);
IF OBJECT_ID(N'dbo.FK_AppDepartment_AppEmployee_Head', N'F') IS NULL
    ALTER TABLE dbo.AppDepartment ADD CONSTRAINT FK_AppDepartment_AppEmployee_Head FOREIGN KEY (HeadEmployeeID) REFERENCES dbo.AppEmployee (EmployeeID);
GO

-- ---------------------------------------------------------------- Employee ↔ reporting location
IF OBJECT_ID(N'dbo.AppEmployeeLocation', N'U') IS NULL
CREATE TABLE dbo.AppEmployeeLocation
(
    EmployeeLocationID  INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppEmployeeLocation PRIMARY KEY,
    EmployeeID          INT          NOT NULL CONSTRAINT FK_AppEmployeeLocation_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    ReportingLocationID INT          NOT NULL CONSTRAINT FK_AppEmployeeLocation_AppReportingLocation REFERENCES dbo.AppReportingLocation (ReportingLocationID),
    IsPrimary           BIT          NOT NULL CONSTRAINT DF_AppEmployeeLocation_IsPrimary DEFAULT (0),
    CreatedUtc          DATETIME2(3) NOT NULL CONSTRAINT DF_AppEmployeeLocation_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    CreatedByEmployeeID INT          NULL,
    CONSTRAINT UX_AppEmployeeLocation_EmployeeID_ReportingLocationID UNIQUE (EmployeeID, ReportingLocationID)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppEmployeeLocation_EmployeeID_Primary' AND object_id = OBJECT_ID(N'dbo.AppEmployeeLocation'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_AppEmployeeLocation_EmployeeID_Primary ON dbo.AppEmployeeLocation (EmployeeID) WHERE IsPrimary = 1;
GO

-- ---------------------------------------------------------------- Allowed attendance categories per employee
IF OBJECT_ID(N'dbo.AppEmployeeAttendanceCategory', N'U') IS NULL
CREATE TABLE dbo.AppEmployeeAttendanceCategory
(
    EmployeeID  INT          NOT NULL CONSTRAINT FK_AppEmployeeAttendanceCategory_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    Category    TINYINT      NOT NULL,   -- AttendanceCategory
    CreatedUtc  DATETIME2(3) NOT NULL CONSTRAINT DF_AppEmployeeAttendanceCategory_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT PK_AppEmployeeAttendanceCategory PRIMARY KEY (EmployeeID, Category),
    CONSTRAINT CK_AppEmployeeAttendanceCategory_Category CHECK (Category BETWEEN 1 AND 5)
);
GO

-- ---------------------------------------------------------------- Credentials (Argon2id encoded hash; never plain text)
IF OBJECT_ID(N'dbo.AppUserCredential', N'U') IS NULL
CREATE TABLE dbo.AppUserCredential
(
    EmployeeID          INT           NOT NULL CONSTRAINT PK_AppUserCredential PRIMARY KEY
                                               CONSTRAINT FK_AppUserCredential_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    PasswordHash        VARCHAR(256)  NOT NULL,  -- $argon2id$v=19$m=65536,t=3,p=2$salt$hash
    MustChangePassword  BIT           NOT NULL CONSTRAINT DF_AppUserCredential_MustChangePassword DEFAULT (1),
    PasswordChangedUtc  DATETIME2(3)  NOT NULL CONSTRAINT DF_AppUserCredential_PasswordChangedUtc DEFAULT (SYSUTCDATETIME()),
    PasswordExpiresUtc  DATETIME2(3)  NULL,
    FailedCount         INT           NOT NULL CONSTRAINT DF_AppUserCredential_FailedCount DEFAULT (0),
    LastFailedUtc       DATETIME2(3)  NULL,
    LockoutEndUtc       DATETIME2(3)  NULL,
    LastLoginUtc        DATETIME2(3)  NULL,
    IsPortalUser        BIT           NOT NULL CONSTRAINT DF_AppUserCredential_IsPortalUser DEFAULT (0),
    IsMobileUser        BIT           NOT NULL CONSTRAINT DF_AppUserCredential_IsMobileUser DEFAULT (1),
    SecurityStamp       UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_AppUserCredential_SecurityStamp DEFAULT (NEWID()),
    CreatedUtc          DATETIME2(3)  NOT NULL CONSTRAINT DF_AppUserCredential_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedUtc          DATETIME2(3)  NULL,
    CONSTRAINT CK_AppUserCredential_FailedCount CHECK (FailedCount >= 0)
);
GO

IF OBJECT_ID(N'dbo.AppPasswordHistory', N'U') IS NULL
CREATE TABLE dbo.AppPasswordHistory
(
    PasswordHistoryID   BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppPasswordHistory PRIMARY KEY,
    EmployeeID          INT           NOT NULL CONSTRAINT FK_AppPasswordHistory_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    PasswordHash        VARCHAR(256)  NOT NULL,
    ChangeReason        VARCHAR(30)   NOT NULL CONSTRAINT DF_AppPasswordHistory_ChangeReason DEFAULT ('Change'),  -- Initial|Change|AdminReset|Bootstrap
    ChangedByEmployeeID INT           NULL,
    CreatedUtc          DATETIME2(3)  NOT NULL CONSTRAINT DF_AppPasswordHistory_CreatedUtc DEFAULT (SYSUTCDATETIME())
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppPasswordHistory_EmployeeID_CreatedUtc' AND object_id = OBJECT_ID(N'dbo.AppPasswordHistory'))
    CREATE NONCLUSTERED INDEX IX_AppPasswordHistory_EmployeeID_CreatedUtc ON dbo.AppPasswordHistory (EmployeeID, CreatedUtc DESC);
GO

-- Status: 1 Pending, 2 Completed (admin reset), 3 Rejected, 4 Expired
IF OBJECT_ID(N'dbo.AppPasswordResetRequest', N'U') IS NULL
CREATE TABLE dbo.AppPasswordResetRequest
(
    PasswordResetRequestID BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppPasswordResetRequest PRIMARY KEY,
    EmployeeID          INT            NULL CONSTRAINT FK_AppPasswordResetRequest_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    EmployeeCodeEntered NVARCHAR(30)   NOT NULL,
    RegisteredMobile    NVARCHAR(20)   NULL,
    DeviceID            UNIQUEIDENTIFIER NULL,
    IpAddress           VARCHAR(45)    NULL,
    Status              TINYINT        NOT NULL CONSTRAINT DF_AppPasswordResetRequest_Status DEFAULT (1),
    RequestedUtc        DATETIME2(3)   NOT NULL CONSTRAINT DF_AppPasswordResetRequest_RequestedUtc DEFAULT (SYSUTCDATETIME()),
    HandledByEmployeeID INT            NULL CONSTRAINT FK_AppPasswordResetRequest_AppEmployee_Handler REFERENCES dbo.AppEmployee (EmployeeID),
    HandledUtc          DATETIME2(3)   NULL,
    Remarks             NVARCHAR(500)  NULL,
    CONSTRAINT CK_AppPasswordResetRequest_Status CHECK (Status BETWEEN 1 AND 4)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppPasswordResetRequest_Status_RequestedUtc' AND object_id = OBJECT_ID(N'dbo.AppPasswordResetRequest'))
    CREATE NONCLUSTERED INDEX IX_AppPasswordResetRequest_Status_RequestedUtc ON dbo.AppPasswordResetRequest (Status, RequestedUtc) INCLUDE (EmployeeID);
GO

-- ---------------------------------------------------------------- Roles & permissions
IF OBJECT_ID(N'dbo.AppRole', N'U') IS NULL
CREATE TABLE dbo.AppRole
(
    RoleID      INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppRole PRIMARY KEY,
    RoleName    NVARCHAR(50)  NOT NULL,
    Description NVARCHAR(300) NULL,
    DataScope   VARCHAR(10)   NOT NULL CONSTRAINT DF_AppRole_DataScope DEFAULT ('self'),  -- all|dept|team|self (claim scope_data)
    IsSystem    BIT           NOT NULL CONSTRAINT DF_AppRole_IsSystem DEFAULT (0),
    IsActive    BIT           NOT NULL CONSTRAINT DF_AppRole_IsActive DEFAULT (1),
    CreatedUtc  DATETIME2(3)  NOT NULL CONSTRAINT DF_AppRole_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedUtc  DATETIME2(3)  NULL,
    CONSTRAINT UX_AppRole_RoleName UNIQUE (RoleName),
    CONSTRAINT CK_AppRole_DataScope CHECK (DataScope IN ('all', 'dept', 'team', 'self'))
);
GO

IF OBJECT_ID(N'dbo.AppPermission', N'U') IS NULL
CREATE TABLE dbo.AppPermission
(
    PermissionID   INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppPermission PRIMARY KEY,
    PermissionCode VARCHAR(64)   NOT NULL,
    Category       NVARCHAR(50)  NOT NULL,
    Description    NVARCHAR(300) NULL,
    CreatedUtc     DATETIME2(3)  NOT NULL CONSTRAINT DF_AppPermission_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT UX_AppPermission_PermissionCode UNIQUE (PermissionCode)
);
GO

IF OBJECT_ID(N'dbo.AppRolePermission', N'U') IS NULL
CREATE TABLE dbo.AppRolePermission
(
    RoleID       INT          NOT NULL CONSTRAINT FK_AppRolePermission_AppRole REFERENCES dbo.AppRole (RoleID),
    PermissionID INT          NOT NULL CONSTRAINT FK_AppRolePermission_AppPermission REFERENCES dbo.AppPermission (PermissionID),
    CreatedUtc   DATETIME2(3) NOT NULL CONSTRAINT DF_AppRolePermission_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT PK_AppRolePermission PRIMARY KEY (RoleID, PermissionID)
);
GO

IF OBJECT_ID(N'dbo.AppUserRole', N'U') IS NULL
CREATE TABLE dbo.AppUserRole
(
    EmployeeID           INT          NOT NULL CONSTRAINT FK_AppUserRole_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    RoleID               INT          NOT NULL CONSTRAINT FK_AppUserRole_AppRole REFERENCES dbo.AppRole (RoleID),
    AssignedUtc          DATETIME2(3) NOT NULL CONSTRAINT DF_AppUserRole_AssignedUtc DEFAULT (SYSUTCDATETIME()),
    AssignedByEmployeeID INT          NULL,
    CONSTRAINT PK_AppUserRole PRIMARY KEY (EmployeeID, RoleID)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppUserRole_RoleID' AND object_id = OBJECT_ID(N'dbo.AppUserRole'))
    CREATE NONCLUSTERED INDEX IX_AppUserRole_RoleID ON dbo.AppUserRole (RoleID);
GO

-- ---------------------------------------------------------------- Devices (DeviceID = app-generated GUID)
IF OBJECT_ID(N'dbo.AppDeviceRegistration', N'U') IS NULL
CREATE TABLE dbo.AppDeviceRegistration
(
    DeviceID                  UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_AppDeviceRegistration PRIMARY KEY NONCLUSTERED,
    RowNo                     BIGINT IDENTITY(1,1) NOT NULL,
    EmployeeID                INT            NOT NULL CONSTRAINT FK_AppDeviceRegistration_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    Status                    TINYINT        NOT NULL CONSTRAINT DF_AppDeviceRegistration_Status DEFAULT (0),  -- DeviceStatus
    Platform                  VARCHAR(20)    NOT NULL CONSTRAINT DF_AppDeviceRegistration_Platform DEFAULT ('android'),
    Manufacturer              NVARCHAR(100)  NULL,
    Model                     NVARCHAR(100)  NULL,
    OsVersion                 NVARCHAR(50)   NULL,
    AppVersion                NVARCHAR(30)   NULL,
    AppBuild                  INT            NULL,
    HardwareId                NVARCHAR(100)  NULL,
    PushToken                 NVARCHAR(500)  NULL,
    RegisteredUtc             DATETIME2(3)   NOT NULL CONSTRAINT DF_AppDeviceRegistration_RegisteredUtc DEFAULT (SYSUTCDATETIME()),
    ApprovedUtc               DATETIME2(3)   NULL,
    ApprovedByEmployeeID      INT            NULL CONSTRAINT FK_AppDeviceRegistration_AppEmployee_Approver REFERENCES dbo.AppEmployee (EmployeeID),
    RevokedUtc                DATETIME2(3)   NULL,
    RevokedByEmployeeID       INT            NULL CONSTRAINT FK_AppDeviceRegistration_AppEmployee_Revoker REFERENCES dbo.AppEmployee (EmployeeID),
    StatusReason              NVARCHAR(300)  NULL,
    LastLoginUtc              DATETIME2(3)   NULL,
    LastSeenUtc               DATETIME2(3)   NULL,   -- any authenticated request
    -- Last heartbeat diagnostics (DeviceHeartbeatRequest)
    LastHeartbeatUtc          DATETIME2(3)   NULL,
    LastDeviceTimeUtc         DATETIME2(3)   NULL,
    LastClockSkewSeconds      INT            NULL,   -- device clock minus server clock
    PendingTransactions       INT            NULL,
    PendingGpsPoints          INT            NULL,
    PendingEvidence           INT            NULL,
    LocalStorageBytes         BIGINT         NULL,
    LastSuccessfulSyncUtc     DATETIME2(3)   NULL,
    LastSyncError             NVARCHAR(1000) NULL,
    LocationPermissionGranted BIT            NULL,
    BackgroundLocationGranted BIT            NULL,
    LocationServicesEnabled   BIT            NULL,
    BatteryOptimizationIgnored BIT           NULL,
    -- Last DeviceSignals
    MockLocationAppDetected   BIT            NULL,
    DeveloperOptionsEnabled   BIT            NULL,
    RootIndicators            BIT            NULL,
    IsEmulator                BIT            NULL,
    AutoTimeEnabled           BIT            NULL,
    BatteryPercent            TINYINT        NULL,
    IsCharging                BIT            NULL,
    NetworkType               NVARCHAR(30)   NULL,
    UpdatedUtc                DATETIME2(3)   NULL,
    CONSTRAINT CK_AppDeviceRegistration_Status CHECK (Status BETWEEN 0 AND 3),
    CONSTRAINT CK_AppDeviceRegistration_BatteryPercent CHECK (BatteryPercent IS NULL OR BatteryPercent <= 100)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppDeviceRegistration_RowNo' AND object_id = OBJECT_ID(N'dbo.AppDeviceRegistration'))
    CREATE UNIQUE CLUSTERED INDEX UX_AppDeviceRegistration_RowNo ON dbo.AppDeviceRegistration (RowNo);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppDeviceRegistration_EmployeeID_Status' AND object_id = OBJECT_ID(N'dbo.AppDeviceRegistration'))
    CREATE NONCLUSTERED INDEX IX_AppDeviceRegistration_EmployeeID_Status ON dbo.AppDeviceRegistration (EmployeeID, Status)
        INCLUDE (LastHeartbeatUtc, LastSuccessfulSyncUtc, AppVersion);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppDeviceRegistration_HardwareId' AND object_id = OBJECT_ID(N'dbo.AppDeviceRegistration'))
    CREATE NONCLUSTERED INDEX IX_AppDeviceRegistration_HardwareId ON dbo.AppDeviceRegistration (HardwareId) INCLUDE (EmployeeID, Status) WHERE HardwareId IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppDeviceRegistration_Status_PendingApproval' AND object_id = OBJECT_ID(N'dbo.AppDeviceRegistration'))
    CREATE NONCLUSTERED INDEX IX_AppDeviceRegistration_Status_PendingApproval ON dbo.AppDeviceRegistration (RegisteredUtc) INCLUDE (EmployeeID) WHERE Status = 0;
GO

-- ---------------------------------------------------------------- Refresh tokens (SHA-256 of opaque token)
IF OBJECT_ID(N'dbo.AppRefreshToken', N'U') IS NULL
CREATE TABLE dbo.AppRefreshToken
(
    RefreshTokenID      BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppRefreshToken PRIMARY KEY,
    TokenHash           CHAR(64)         NOT NULL,
    FamilyID            UNIQUEIDENTIFIER NOT NULL,
    SessionID           UNIQUEIDENTIFIER NOT NULL,   -- JWT 'sid'
    EmployeeID          INT              NOT NULL CONSTRAINT FK_AppRefreshToken_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    DeviceID            UNIQUEIDENTIFIER NULL CONSTRAINT FK_AppRefreshToken_AppDeviceRegistration REFERENCES dbo.AppDeviceRegistration (DeviceID),
    Client              VARCHAR(10)      NOT NULL CONSTRAINT DF_AppRefreshToken_Client DEFAULT ('mobile'),  -- mobile|portal
    IssuedUtc           DATETIME2(3)     NOT NULL CONSTRAINT DF_AppRefreshToken_IssuedUtc DEFAULT (SYSUTCDATETIME()),
    ExpiresUtc          DATETIME2(3)     NOT NULL,
    LastUsedUtc         DATETIME2(3)     NULL,
    RevokedUtc          DATETIME2(3)     NULL,
    RevokedReason       VARCHAR(30)      NULL,       -- Rotated|Logout|ReuseDetected|AdminRevoked|DeviceRevoked|PasswordChanged
    ReplacedByTokenID   BIGINT           NULL CONSTRAINT FK_AppRefreshToken_AppRefreshToken REFERENCES dbo.AppRefreshToken (RefreshTokenID),
    CreatedByIp         VARCHAR(45)      NULL,
    CONSTRAINT UX_AppRefreshToken_TokenHash UNIQUE (TokenHash),
    CONSTRAINT CK_AppRefreshToken_TokenHash CHECK (LEN(TokenHash) = 64 AND TokenHash COLLATE Latin1_General_BIN NOT LIKE '%[^0-9a-f]%'),
    CONSTRAINT CK_AppRefreshToken_Client CHECK (Client IN ('mobile', 'portal'))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppRefreshToken_FamilyID' AND object_id = OBJECT_ID(N'dbo.AppRefreshToken'))
    CREATE NONCLUSTERED INDEX IX_AppRefreshToken_FamilyID ON dbo.AppRefreshToken (FamilyID) INCLUDE (RevokedUtc);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppRefreshToken_EmployeeID_Active' AND object_id = OBJECT_ID(N'dbo.AppRefreshToken'))
    CREATE NONCLUSTERED INDEX IX_AppRefreshToken_EmployeeID_Active ON dbo.AppRefreshToken (EmployeeID, DeviceID) INCLUDE (ExpiresUtc, FamilyID) WHERE RevokedUtc IS NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppRefreshToken_ExpiresUtc' AND object_id = OBJECT_ID(N'dbo.AppRefreshToken'))
    CREATE NONCLUSTERED INDEX IX_AppRefreshToken_ExpiresUtc ON dbo.AppRefreshToken (ExpiresUtc);
GO

-- ---------------------------------------------------------------- Login audit / security events / data access
IF OBJECT_ID(N'dbo.AppLoginAudit', N'U') IS NULL
CREATE TABLE dbo.AppLoginAudit
(
    LoginAuditID        BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppLoginAudit PRIMARY KEY,
    EmployeeID          INT              NULL,       -- NULL when the code entered is unknown
    EmployeeCodeEntered NVARCHAR(30)     NOT NULL,
    DeviceID            UNIQUEIDENTIFIER NULL,
    Channel             VARCHAR(10)      NOT NULL,   -- mobile|portal|offline
    Result              TINYINT          NOT NULL,   -- LoginResultCode
    AttemptUtc          DATETIME2(3)     NOT NULL CONSTRAINT DF_AppLoginAudit_AttemptUtc DEFAULT (SYSUTCDATETIME()),
    IpAddress           VARCHAR(45)      NULL,
    UserAgent           NVARCHAR(400)    NULL,
    AppVersion          NVARCHAR(30)     NULL,
    Details             NVARCHAR(500)    NULL,
    CONSTRAINT CK_AppLoginAudit_Result CHECK (Result BETWEEN 0 AND 8),
    CONSTRAINT CK_AppLoginAudit_Channel CHECK (Channel IN ('mobile', 'portal', 'offline'))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppLoginAudit_EmployeeID_AttemptUtc' AND object_id = OBJECT_ID(N'dbo.AppLoginAudit'))
    CREATE NONCLUSTERED INDEX IX_AppLoginAudit_EmployeeID_AttemptUtc ON dbo.AppLoginAudit (EmployeeID, AttemptUtc) INCLUDE (Result, DeviceID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppLoginAudit_AttemptUtc' AND object_id = OBJECT_ID(N'dbo.AppLoginAudit'))
    CREATE NONCLUSTERED INDEX IX_AppLoginAudit_AttemptUtc ON dbo.AppLoginAudit (AttemptUtc) INCLUDE (Result, EmployeeCodeEntered, IpAddress);
GO

IF OBJECT_ID(N'dbo.AppSecurityEvent', N'U') IS NULL
CREATE TABLE dbo.AppSecurityEvent
(
    SecurityEventID BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppSecurityEvent PRIMARY KEY,
    EventType       VARCHAR(50)      NOT NULL,   -- e.g. ACCOUNT_LOCKED, TOKEN_REUSE, DEVICE_REVOKED, MOCK_LOCATION
    Severity        TINYINT          NOT NULL CONSTRAINT DF_AppSecurityEvent_Severity DEFAULT (2),  -- AlertSeverity
    EmployeeID      INT              NULL,
    DeviceID        UNIQUEIDENTIFIER NULL,
    OccurredUtc     DATETIME2(3)     NOT NULL CONSTRAINT DF_AppSecurityEvent_OccurredUtc DEFAULT (SYSUTCDATETIME()),
    IpAddress       VARCHAR(45)      NULL,
    CorrelationId   VARCHAR(100)     NULL,
    Details         NVARCHAR(2000)   NULL,
    CONSTRAINT CK_AppSecurityEvent_Severity CHECK (Severity BETWEEN 1 AND 4)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppSecurityEvent_OccurredUtc' AND object_id = OBJECT_ID(N'dbo.AppSecurityEvent'))
    CREATE NONCLUSTERED INDEX IX_AppSecurityEvent_OccurredUtc ON dbo.AppSecurityEvent (OccurredUtc) INCLUDE (EventType, Severity, EmployeeID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppSecurityEvent_EmployeeID_OccurredUtc' AND object_id = OBJECT_ID(N'dbo.AppSecurityEvent'))
    CREATE NONCLUSTERED INDEX IX_AppSecurityEvent_EmployeeID_OccurredUtc ON dbo.AppSecurityEvent (EmployeeID, OccurredUtc) WHERE EmployeeID IS NOT NULL;
GO

IF OBJECT_ID(N'dbo.AppDataAccessLog', N'U') IS NULL
CREATE TABLE dbo.AppDataAccessLog
(
    DataAccessLogID   BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppDataAccessLog PRIMARY KEY,
    ViewerEmployeeID  INT            NOT NULL,
    SubjectEmployeeID INT            NULL,
    AccessType        VARCHAR(40)    NOT NULL,   -- LiveLocation|RouteHistory|Evidence|Export|Report|ReferencePhoto
    EntityType        VARCHAR(50)    NULL,
    EntityID          NVARCHAR(100)  NULL,
    AccessedUtc       DATETIME2(3)   NOT NULL CONSTRAINT DF_AppDataAccessLog_AccessedUtc DEFAULT (SYSUTCDATETIME()),
    IpAddress         VARCHAR(45)    NULL,
    Details           NVARCHAR(1000) NULL
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppDataAccessLog_SubjectEmployeeID_AccessedUtc' AND object_id = OBJECT_ID(N'dbo.AppDataAccessLog'))
    CREATE NONCLUSTERED INDEX IX_AppDataAccessLog_SubjectEmployeeID_AccessedUtc ON dbo.AppDataAccessLog (SubjectEmployeeID, AccessedUtc) INCLUDE (ViewerEmployeeID, AccessType);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppDataAccessLog_ViewerEmployeeID_AccessedUtc' AND object_id = OBJECT_ID(N'dbo.AppDataAccessLog'))
    CREATE NONCLUSTERED INDEX IX_AppDataAccessLog_ViewerEmployeeID_AccessedUtc ON dbo.AppDataAccessLog (ViewerEmployeeID, AccessedUtc) INCLUDE (SubjectEmployeeID, AccessType);
GO
