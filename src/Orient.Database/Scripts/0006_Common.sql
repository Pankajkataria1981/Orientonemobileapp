-- =====================================================================================================
-- 0006_Common.sql  —  Settings, sync audit, activity timeline, notifications, alerts, approvals,
--                     tamper-evident audit log, app releases, e-mail outbox, retention runs
-- Idempotent: safe to re-run.
-- =====================================================================================================

-- Settings. ScopeType 'Global' (ScopeID NULL) | 'Department' (ScopeID = DepartmentID) | 'Employee' (ScopeID = EmployeeID).
-- Read by Orient.Infrastructure.Core.SqlSettingsProvider: SELECT SettingKey, ScopeType, ScopeID, SettingValue.
-- Write ONLY through dbo.usp_AppSettings_Set (validation + history + version bump).
-- Procedures/views/filtered indexes require these; set explicitly so the script is safe in sqlcmd/SSMS too.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.AppSettings', N'U') IS NULL
CREATE TABLE dbo.AppSettings
(
    SettingID           INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppSettings PRIMARY KEY,
    SettingKey          VARCHAR(100)   NOT NULL,
    ScopeType           VARCHAR(20)    NOT NULL CONSTRAINT DF_AppSettings_ScopeType DEFAULT ('Global'),
    ScopeID             INT            NULL,
    SettingValue        NVARCHAR(1000) NULL,
    DataType            VARCHAR(10)    NOT NULL,   -- int|decimal|bool|string|time
    Category            VARCHAR(30)    NOT NULL,
    Description         NVARCHAR(500)  NULL,
    DefaultValue        NVARCHAR(1000) NULL,
    MinValue            DECIMAL(18,4)  NULL,
    MaxValue            DECIMAL(18,4)  NULL,
    IsEmployeeVisible   BIT            NOT NULL CONSTRAINT DF_AppSettings_IsEmployeeVisible DEFAULT (0),
    UpdatedUtc          DATETIME2(3)   NOT NULL CONSTRAINT DF_AppSettings_UpdatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedByEmployeeID INT            NULL,
    CONSTRAINT CK_AppSettings_ScopeType CHECK (ScopeType IN ('Global', 'Department', 'Employee')),
    CONSTRAINT CK_AppSettings_ScopeID CHECK ((ScopeType = 'Global' AND ScopeID IS NULL) OR (ScopeType <> 'Global' AND ScopeID IS NOT NULL)),
    CONSTRAINT CK_AppSettings_DataType CHECK (DataType IN ('int', 'decimal', 'bool', 'string', 'time')),
    CONSTRAINT CK_AppSettings_MinMax CHECK (MinValue IS NULL OR MaxValue IS NULL OR MinValue <= MaxValue)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppSettings_SettingKey_ScopeType_ScopeID' AND object_id = OBJECT_ID(N'dbo.AppSettings'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_AppSettings_SettingKey_ScopeType_ScopeID ON dbo.AppSettings (SettingKey, ScopeType, ScopeID) INCLUDE (SettingValue);
GO

-- Single row. Version is incremented by every settings change (clients compare SettingsVersion).
IF OBJECT_ID(N'dbo.AppSettingsVersion', N'U') IS NULL
CREATE TABLE dbo.AppSettingsVersion
(
    SettingsVersionID TINYINT      NOT NULL CONSTRAINT PK_AppSettingsVersion PRIMARY KEY CONSTRAINT DF_AppSettingsVersion_SettingsVersionID DEFAULT (1),
    Version           BIGINT       NOT NULL,
    UpdatedUtc        DATETIME2(3) NOT NULL CONSTRAINT DF_AppSettingsVersion_UpdatedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_AppSettingsVersion_SingleRow CHECK (SettingsVersionID = 1),
    CONSTRAINT CK_AppSettingsVersion_Version CHECK (Version >= 1)
);
GO

IF OBJECT_ID(N'dbo.AppSettingsHistory', N'U') IS NULL
CREATE TABLE dbo.AppSettingsHistory
(
    SettingsHistoryID   BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppSettingsHistory PRIMARY KEY,
    SettingKey          VARCHAR(100)   NOT NULL,
    ScopeType           VARCHAR(20)    NOT NULL,
    ScopeID             INT            NULL,
    OldValue            NVARCHAR(1000) NULL,
    NewValue            NVARCHAR(1000) NULL,       -- NULL = override removed
    SettingsVersion     BIGINT         NOT NULL,
    ChangedByEmployeeID INT            NULL,
    ChangedUtc          DATETIME2(3)   NOT NULL CONSTRAINT DF_AppSettingsHistory_ChangedUtc DEFAULT (SYSUTCDATETIME()),
    Reason              NVARCHAR(500)  NULL
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppSettingsHistory_SettingKey_ChangedUtc' AND object_id = OBJECT_ID(N'dbo.AppSettingsHistory'))
    CREATE NONCLUSTERED INDEX IX_AppSettingsHistory_SettingKey_ChangedUtc ON dbo.AppSettingsHistory (SettingKey, ChangedUtc);
GO

-- One row per sync/upload API call (clock-tamper signal: device clock vs server clock)
IF OBJECT_ID(N'dbo.AppSyncAudit', N'U') IS NULL
CREATE TABLE dbo.AppSyncAudit
(
    SyncAuditID       BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppSyncAudit PRIMARY KEY,
    EmployeeID        INT              NULL,
    DeviceID          UNIQUEIDENTIFIER NULL,
    Endpoint          VARCHAR(100)     NOT NULL,
    CorrelationId     VARCHAR(100)     NULL,
    DeviceClockUtc    DATETIME2(3)     NULL,
    ServerReceivedUtc DATETIME2(3)     NOT NULL CONSTRAINT DF_AppSyncAudit_ServerReceivedUtc DEFAULT (SYSUTCDATETIME()),
    ClockSkewSeconds  INT              NULL,
    ItemsReceived     INT              NOT NULL CONSTRAINT DF_AppSyncAudit_ItemsReceived DEFAULT (0),
    ItemsAccepted     INT              NOT NULL CONSTRAINT DF_AppSyncAudit_ItemsAccepted DEFAULT (0),
    ItemsDuplicate    INT              NOT NULL CONSTRAINT DF_AppSyncAudit_ItemsDuplicate DEFAULT (0),
    ItemsRejected     INT              NOT NULL CONSTRAINT DF_AppSyncAudit_ItemsRejected DEFAULT (0),
    HttpStatus        SMALLINT         NOT NULL,
    ErrorCode         VARCHAR(50)      NULL,
    ErrorMessage      NVARCHAR(1000)   NULL,
    DurationMs        INT              NULL,
    PayloadBytes      INT              NULL,
    AppVersion        NVARCHAR(30)     NULL
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppSyncAudit_DeviceID_ServerReceivedUtc' AND object_id = OBJECT_ID(N'dbo.AppSyncAudit'))
    CREATE NONCLUSTERED INDEX IX_AppSyncAudit_DeviceID_ServerReceivedUtc ON dbo.AppSyncAudit (DeviceID, ServerReceivedUtc) INCLUDE (HttpStatus, ClockSkewSeconds);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppSyncAudit_EmployeeID_ServerReceivedUtc' AND object_id = OBJECT_ID(N'dbo.AppSyncAudit'))
    CREATE NONCLUSTERED INDEX IX_AppSyncAudit_EmployeeID_ServerReceivedUtc ON dbo.AppSyncAudit (EmployeeID, ServerReceivedUtc) INCLUDE (HttpStatus, Endpoint);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppSyncAudit_Errors' AND object_id = OBJECT_ID(N'dbo.AppSyncAudit'))
    CREATE NONCLUSTERED INDEX IX_AppSyncAudit_Errors ON dbo.AppSyncAudit (ServerReceivedUtc) INCLUDE (DeviceID, EmployeeID, ErrorCode, Endpoint) WHERE HttpStatus >= 400;
GO

-- One row per business event. ReferenceType = OwnerType; (ReferenceType, ReferenceID, ActivityType) is unique → idempotent.
IF OBJECT_ID(N'dbo.AppActivityTimeline', N'U') IS NULL
CREATE TABLE dbo.AppActivityTimeline
(
    ActivityID         BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppActivityTimeline PRIMARY KEY,
    EmployeeID         INT              NOT NULL CONSTRAINT FK_AppActivityTimeline_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    DeviceID           UNIQUEIDENTIFIER NULL,
    ActivityType       SMALLINT         NOT NULL,   -- ActivityType
    ActivityDateLocal  DATE             NOT NULL,
    OccurredUtc        DATETIME2(3)     NOT NULL,
    Latitude           DECIMAL(9,6)     NULL,
    Longitude          DECIMAL(9,6)     NULL,
    ReferenceType      TINYINT          NULL,       -- OwnerType
    ReferenceID        UNIQUEIDENTIFIER NULL,
    Summary            NVARCHAR(500)    NOT NULL,
    VerificationStatus TINYINT          NULL,
    EvidenceCount      INT              NOT NULL CONSTRAINT DF_AppActivityTimeline_EvidenceCount DEFAULT (0),
    CreatedUtc         DATETIME2(3)     NOT NULL CONSTRAINT DF_AppActivityTimeline_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedUtc         DATETIME2(3)     NULL,
    CONSTRAINT CK_AppActivityTimeline_ActivityType CHECK (ActivityType BETWEEN 1 AND 12),
    CONSTRAINT CK_AppActivityTimeline_ReferenceType CHECK (ReferenceType IS NULL OR ReferenceType BETWEEN 1 AND 4),
    CONSTRAINT CK_AppActivityTimeline_VerificationStatus CHECK (VerificationStatus IS NULL OR VerificationStatus BETWEEN 0 AND 4)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppActivityTimeline_EmployeeID_ActivityDateLocal_OccurredUtc' AND object_id = OBJECT_ID(N'dbo.AppActivityTimeline'))
    CREATE NONCLUSTERED INDEX IX_AppActivityTimeline_EmployeeID_ActivityDateLocal_OccurredUtc ON dbo.AppActivityTimeline (EmployeeID, ActivityDateLocal, OccurredUtc)
        INCLUDE (ActivityType, Summary, ReferenceType, ReferenceID, VerificationStatus, EvidenceCount, Latitude, Longitude);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppActivityTimeline_Reference' AND object_id = OBJECT_ID(N'dbo.AppActivityTimeline'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_AppActivityTimeline_Reference ON dbo.AppActivityTimeline (ReferenceType, ReferenceID, ActivityType) WHERE ReferenceID IS NOT NULL;
GO

IF OBJECT_ID(N'dbo.AppNotification', N'U') IS NULL
CREATE TABLE dbo.AppNotification
(
    NotificationID BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppNotification PRIMARY KEY,
    EmployeeID     INT              NOT NULL CONSTRAINT FK_AppNotification_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    Title          NVARCHAR(200)    NOT NULL,
    Body           NVARCHAR(2000)   NOT NULL,
    Category       VARCHAR(30)      NULL,
    ReferenceType  TINYINT          NULL,
    ReferenceID    UNIQUEIDENTIFIER NULL,
    CreatedUtc     DATETIME2(3)     NOT NULL CONSTRAINT DF_AppNotification_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    IsRead         BIT              NOT NULL CONSTRAINT DF_AppNotification_IsRead DEFAULT (0),
    ReadUtc        DATETIME2(3)     NULL,
    PushSentUtc    DATETIME2(3)     NULL,
    ExpiresUtc     DATETIME2(3)     NULL
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppNotification_EmployeeID_IsRead_CreatedUtc' AND object_id = OBJECT_ID(N'dbo.AppNotification'))
    CREATE NONCLUSTERED INDEX IX_AppNotification_EmployeeID_IsRead_CreatedUtc ON dbo.AppNotification (EmployeeID, IsRead, CreatedUtc DESC) INCLUDE (Title, Category);
GO

-- Operational alerts (incl. tracking alerts → vw_AppTrackingAlert). One OPEN alert per DedupKey (filtered unique index).
IF OBJECT_ID(N'dbo.AppAlert', N'U') IS NULL
CREATE TABLE dbo.AppAlert
(
    AlertID                  BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppAlert PRIMARY KEY,
    AlertType                SMALLINT         NOT NULL,   -- AlertType
    Severity                 TINYINT          NOT NULL,   -- AlertSeverity
    Status                   TINYINT          NOT NULL CONSTRAINT DF_AppAlert_Status DEFAULT (1),  -- AlertStatus
    DedupKey                 NVARCHAR(200)    NOT NULL,   -- e.g. 'GpsNotUpdating:emp:42'
    Title                    NVARCHAR(200)    NOT NULL,
    Message                  NVARCHAR(2000)   NULL,
    Details                  NVARCHAR(4000)   NULL,
    EmployeeID               INT              NULL CONSTRAINT FK_AppAlert_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    DeviceID                 UNIQUEIDENTIFIER NULL,
    DepartmentID             INT              NULL,
    ReferenceType            TINYINT          NULL,       -- OwnerType
    ReferenceID              UNIQUEIDENTIFIER NULL,
    Latitude                 DECIMAL(9,6)     NULL,
    Longitude                DECIMAL(9,6)     NULL,
    FirstSeenUtc             DATETIME2(3)     NOT NULL CONSTRAINT DF_AppAlert_FirstSeenUtc DEFAULT (SYSUTCDATETIME()),
    LastSeenUtc              DATETIME2(3)     NOT NULL CONSTRAINT DF_AppAlert_LastSeenUtc DEFAULT (SYSUTCDATETIME()),
    OccurrenceCount          INT              NOT NULL CONSTRAINT DF_AppAlert_OccurrenceCount DEFAULT (1),
    NotifiedUtc              DATETIME2(3)     NULL,
    AcknowledgedByEmployeeID INT              NULL CONSTRAINT FK_AppAlert_AppEmployee_Ack REFERENCES dbo.AppEmployee (EmployeeID),
    AcknowledgedUtc          DATETIME2(3)     NULL,
    ResolvedByEmployeeID     INT              NULL CONSTRAINT FK_AppAlert_AppEmployee_Resolver REFERENCES dbo.AppEmployee (EmployeeID),
    ResolvedUtc              DATETIME2(3)     NULL,
    ResolutionRemarks        NVARCHAR(1000)   NULL,
    CONSTRAINT CK_AppAlert_AlertType CHECK (AlertType BETWEEN 1 AND 18),
    CONSTRAINT CK_AppAlert_Severity CHECK (Severity BETWEEN 1 AND 4),
    CONSTRAINT CK_AppAlert_Status CHECK (Status BETWEEN 1 AND 4),
    CONSTRAINT CK_AppAlert_ReferenceType CHECK (ReferenceType IS NULL OR ReferenceType BETWEEN 1 AND 4),
    CONSTRAINT CK_AppAlert_OccurrenceCount CHECK (OccurrenceCount >= 1)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppAlert_DedupKey_Open' AND object_id = OBJECT_ID(N'dbo.AppAlert'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_AppAlert_DedupKey_Open ON dbo.AppAlert (DedupKey) WHERE Status IN (1, 2);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppAlert_Status_LastSeenUtc' AND object_id = OBJECT_ID(N'dbo.AppAlert'))
    CREATE NONCLUSTERED INDEX IX_AppAlert_Status_LastSeenUtc ON dbo.AppAlert (Status, LastSeenUtc) INCLUDE (AlertType, Severity, EmployeeID, DepartmentID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppAlert_EmployeeID_Status' AND object_id = OBJECT_ID(N'dbo.AppAlert'))
    CREATE NONCLUSTERED INDEX IX_AppAlert_EmployeeID_Status ON dbo.AppAlert (EmployeeID, Status) INCLUDE (AlertType, Severity, LastSeenUtc) WHERE EmployeeID IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppAlert_Reference' AND object_id = OBJECT_ID(N'dbo.AppAlert'))
    CREATE NONCLUSTERED INDEX IX_AppAlert_Reference ON dbo.AppAlert (ReferenceType, ReferenceID) INCLUDE (Status) WHERE ReferenceID IS NOT NULL;
GO

-- Reviewer decisions on any owner (Decision/ToStatus = VerificationStatus)
IF OBJECT_ID(N'dbo.AppApprovalHistory', N'U') IS NULL
CREATE TABLE dbo.AppApprovalHistory
(
    ApprovalHistoryID   BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppApprovalHistory PRIMARY KEY,
    OwnerType           TINYINT          NOT NULL,
    OwnerID             UNIQUEIDENTIFIER NOT NULL,
    FromStatus          TINYINT          NULL,
    ToStatus            TINYINT          NOT NULL,
    Remarks             NVARCHAR(1000)   NOT NULL,
    DecidedByEmployeeID INT              NOT NULL CONSTRAINT FK_AppApprovalHistory_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    DecidedUtc          DATETIME2(3)     NOT NULL CONSTRAINT DF_AppApprovalHistory_DecidedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_AppApprovalHistory_OwnerType CHECK (OwnerType BETWEEN 1 AND 4),
    CONSTRAINT CK_AppApprovalHistory_ToStatus CHECK (ToStatus BETWEEN 0 AND 4),
    CONSTRAINT CK_AppApprovalHistory_FromStatus CHECK (FromStatus IS NULL OR FromStatus BETWEEN 0 AND 4)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppApprovalHistory_OwnerType_OwnerID' AND object_id = OBJECT_ID(N'dbo.AppApprovalHistory'))
    CREATE NONCLUSTERED INDEX IX_AppApprovalHistory_OwnerType_OwnerID ON dbo.AppApprovalHistory (OwnerType, OwnerID, DecidedUtc);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppApprovalHistory_DecidedByEmployeeID_DecidedUtc' AND object_id = OBJECT_ID(N'dbo.AppApprovalHistory'))
    CREATE NONCLUSTERED INDEX IX_AppApprovalHistory_DecidedByEmployeeID_DecidedUtc ON dbo.AppApprovalHistory (DecidedByEmployeeID, DecidedUtc);
GO

-- Tamper-evident audit log. Append ONLY via dbo.usp_AppAuditLog_Insert (hash chain).
-- UPDATE/DELETE blocked by trigger TR_AppAuditLog_BlockModify (0009) + DENY (0016).
IF OBJECT_ID(N'dbo.AppAuditLog', N'U') IS NULL
CREATE TABLE dbo.AppAuditLog
(
    AuditID         BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppAuditLog PRIMARY KEY,
    OccurredUtc     DATETIME2(3)   NOT NULL,
    ActorEmployeeID INT            NULL,
    ActorType       VARCHAR(20)    NOT NULL,   -- Employee|Admin|System|Device
    Action          VARCHAR(100)   NOT NULL,
    EntityType      VARCHAR(100)   NOT NULL,
    EntityID        NVARCHAR(100)  NULL,
    OldValues       NVARCHAR(MAX)  NULL,
    NewValues       NVARCHAR(MAX)  NULL,
    IpAddress       VARCHAR(45)    NULL,
    CorrelationId   VARCHAR(100)   NULL,
    PrevHash        BINARY(32)     NOT NULL,   -- RowHash of the previous row (0x00..00 for the first row)
    RowHash         BINARY(32)     NOT NULL    -- SHA-256(PrevHash + field hash + OldValues hash + NewValues hash)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppAuditLog_EntityType_EntityID_OccurredUtc' AND object_id = OBJECT_ID(N'dbo.AppAuditLog'))
    CREATE NONCLUSTERED INDEX IX_AppAuditLog_EntityType_EntityID_OccurredUtc ON dbo.AppAuditLog (EntityType, EntityID, OccurredUtc) INCLUDE (Action, ActorEmployeeID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppAuditLog_OccurredUtc' AND object_id = OBJECT_ID(N'dbo.AppAuditLog'))
    CREATE NONCLUSTERED INDEX IX_AppAuditLog_OccurredUtc ON dbo.AppAuditLog (OccurredUtc) INCLUDE (Action, EntityType, ActorEmployeeID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppAuditLog_ActorEmployeeID_OccurredUtc' AND object_id = OBJECT_ID(N'dbo.AppAuditLog'))
    CREATE NONCLUSTERED INDEX IX_AppAuditLog_ActorEmployeeID_OccurredUtc ON dbo.AppAuditLog (ActorEmployeeID, OccurredUtc) INCLUDE (Action, EntityType) WHERE ActorEmployeeID IS NOT NULL;
GO

-- APK releases for in-app update (AppReleaseDto). Binary stored in evidence store releases/ folder.
IF OBJECT_ID(N'dbo.AppAppRelease', N'U') IS NULL
CREATE TABLE dbo.AppAppRelease
(
    ReleaseID               INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppAppRelease PRIMARY KEY,
    Platform                VARCHAR(20)    NOT NULL CONSTRAINT DF_AppAppRelease_Platform DEFAULT ('android'),
    VersionName             NVARCHAR(30)   NOT NULL,
    VersionCode             INT            NOT NULL,
    MinSupportedVersionCode INT            NOT NULL CONSTRAINT DF_AppAppRelease_MinSupportedVersionCode DEFAULT (0),
    Mandatory               BIT            NOT NULL CONSTRAINT DF_AppAppRelease_Mandatory DEFAULT (0),
    ReleaseNotes            NVARCHAR(2000) NULL,
    ReleaseNotesHindi       NVARCHAR(2000) NULL,
    FileSizeBytes           BIGINT         NOT NULL,
    Sha256                  CHAR(64)       NOT NULL,
    DownloadPath            NVARCHAR(400)  NOT NULL,   -- relative path in evidence store (releases/...)
    IsPublished             BIT            NOT NULL CONSTRAINT DF_AppAppRelease_IsPublished DEFAULT (0),
    PublishedUtc            DATETIME2(3)   NULL,
    WithdrawnUtc            DATETIME2(3)   NULL,
    UploadedByEmployeeID    INT            NULL CONSTRAINT FK_AppAppRelease_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    CreatedUtc              DATETIME2(3)   NOT NULL CONSTRAINT DF_AppAppRelease_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT UX_AppAppRelease_Platform_VersionCode UNIQUE (Platform, VersionCode),
    CONSTRAINT CK_AppAppRelease_Sha256 CHECK (LEN(Sha256) = 64 AND Sha256 COLLATE Latin1_General_BIN NOT LIKE '%[^0-9a-f]%'),
    CONSTRAINT CK_AppAppRelease_VersionCode CHECK (VersionCode > 0 AND MinSupportedVersionCode >= 0 AND MinSupportedVersionCode <= VersionCode),
    CONSTRAINT CK_AppAppRelease_FileSizeBytes CHECK (FileSizeBytes > 0)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppAppRelease_Published' AND object_id = OBJECT_ID(N'dbo.AppAppRelease'))
    CREATE NONCLUSTERED INDEX IX_AppAppRelease_Published ON dbo.AppAppRelease (Platform, VersionCode DESC) WHERE IsPublished = 1;
GO

-- Status: 0 Pending, 1 Sending, 2 Sent, 3 Failed (will retry), 4 Abandoned
IF OBJECT_ID(N'dbo.AppEmailOutbox', N'U') IS NULL
CREATE TABLE dbo.AppEmailOutbox
(
    EmailID         BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppEmailOutbox PRIMARY KEY,
    ToAddress       NVARCHAR(1000) NOT NULL,
    CcAddress       NVARCHAR(1000) NULL,
    Subject         NVARCHAR(300)  NOT NULL,
    Body            NVARCHAR(MAX)  NOT NULL,
    IsHtml          BIT            NOT NULL CONSTRAINT DF_AppEmailOutbox_IsHtml DEFAULT (1),
    Status          TINYINT        NOT NULL CONSTRAINT DF_AppEmailOutbox_Status DEFAULT (0),
    Attempts        INT            NOT NULL CONSTRAINT DF_AppEmailOutbox_Attempts DEFAULT (0),
    NextAttemptUtc  DATETIME2(3)   NOT NULL CONSTRAINT DF_AppEmailOutbox_NextAttemptUtc DEFAULT (SYSUTCDATETIME()),
    LastError       NVARCHAR(1000) NULL,
    ReferenceType   VARCHAR(30)    NULL,
    ReferenceID     NVARCHAR(100)  NULL,
    CreatedUtc      DATETIME2(3)   NOT NULL CONSTRAINT DF_AppEmailOutbox_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    SentUtc         DATETIME2(3)   NULL,
    CONSTRAINT CK_AppEmailOutbox_Status CHECK (Status BETWEEN 0 AND 4)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppEmailOutbox_Pending' AND object_id = OBJECT_ID(N'dbo.AppEmailOutbox'))
    CREATE NONCLUSTERED INDEX IX_AppEmailOutbox_Pending ON dbo.AppEmailOutbox (NextAttemptUtc) INCLUDE (Status, Attempts) WHERE Status IN (0, 3);
GO

-- Status: Running|Succeeded|Failed|Refused
IF OBJECT_ID(N'dbo.AppRetentionRun', N'U') IS NULL
CREATE TABLE dbo.AppRetentionRun
(
    RetentionRunID BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppRetentionRun PRIMARY KEY,
    JobName        VARCHAR(50)    NOT NULL,
    CutoffUtc      DATETIME2(3)   NULL,
    BatchSize      INT            NULL,
    StartedUtc     DATETIME2(3)   NOT NULL CONSTRAINT DF_AppRetentionRun_StartedUtc DEFAULT (SYSUTCDATETIME()),
    FinishedUtc    DATETIME2(3)   NULL,
    RowsAffected   BIGINT         NOT NULL CONSTRAINT DF_AppRetentionRun_RowsAffected DEFAULT (0),
    BatchesRun     INT            NOT NULL CONSTRAINT DF_AppRetentionRun_BatchesRun DEFAULT (0),
    Status         VARCHAR(10)    NOT NULL CONSTRAINT DF_AppRetentionRun_Status DEFAULT ('Running'),
    Message        NVARCHAR(2000) NULL,
    ExecutedBy     NVARCHAR(128)  NOT NULL CONSTRAINT DF_AppRetentionRun_ExecutedBy DEFAULT (SUSER_SNAME()),
    CONSTRAINT CK_AppRetentionRun_Status CHECK (Status IN ('Running', 'Succeeded', 'Failed', 'Refused'))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppRetentionRun_JobName_StartedUtc' AND object_id = OBJECT_ID(N'dbo.AppRetentionRun'))
    CREATE NONCLUSTERED INDEX IX_AppRetentionRun_JobName_StartedUtc ON dbo.AppRetentionRun (JobName, StartedUtc DESC);
GO
