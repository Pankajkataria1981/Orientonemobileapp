-- =====================================================================================================
-- 0022_Leave.sql  —  Enterprise module M2: leave masters, eligibility, policies, holidays, requests, approvals,
-- approval hierarchy, balances + ledger (no double deduction), attachments, append-only leave audit.
-- Table script (apply once). SQL Server 2014 (compatibility level 120). Idempotent: safe to re-run.
-- Binding design: docs/ENTERPRISE_MODULES_DESIGN.md §4. Seeds (types, purposes, neutral policies) in 0025.
--   AppLeaveRequest.Status: 2 PendingApproval 3 Approved 4 Rejected 5 Cancelled 6 ClarificationRequired
--   LeaveKind: 1 Short 2 FullDay;  MarriageFor: 1 Self 2 Brother 3 Sister
--   AppLeaveApproval.Decision: 1 Approve 2 Reject 3 Clarify 4 HrOverrideApprove 5 HrOverrideReject
--   No fictitious balances: no AppLeaveBalance row = balance "not maintained" (API returns Available = null).
-- Error numbers 50250-50259 (triggers).
-- =====================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- ---------------------------------------------------------------- Leave types (entitlement categories)
IF OBJECT_ID(N'dbo.AppLeaveTypeMaster', N'U') IS NULL
CREATE TABLE dbo.AppLeaveTypeMaster
(
    LeaveTypeID       INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppLeaveTypeMaster PRIMARY KEY,
    LeaveTypeCode     VARCHAR(10)    NOT NULL,     -- CL SL EL CO LWP SHL
    LeaveTypeName     NVARCHAR(100)  NOT NULL,
    LeaveTypeNameHindi NVARCHAR(100) NULL,
    TracksBalance     BIT            NOT NULL CONSTRAINT DF_AppLeaveTypeMaster_TracksBalance DEFAULT (0),
    SortOrder         INT            NOT NULL CONSTRAINT DF_AppLeaveTypeMaster_SortOrder DEFAULT (0),
    IsActive          BIT            NOT NULL CONSTRAINT DF_AppLeaveTypeMaster_IsActive DEFAULT (1),
    CreatedUtc        DATETIME2(3)   NOT NULL CONSTRAINT DF_AppLeaveTypeMaster_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedUtc        DATETIME2(3)   NULL,
    CONSTRAINT UX_AppLeaveTypeMaster_LeaveTypeCode UNIQUE (LeaveTypeCode)
);
GO

-- ---------------------------------------------------------------- Leave purposes
IF OBJECT_ID(N'dbo.AppLeavePurposeMaster', N'U') IS NULL
CREATE TABLE dbo.AppLeavePurposeMaster
(
    PurposeID            INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppLeavePurposeMaster PRIMARY KEY,
    PurposeCode          VARCHAR(20)    NOT NULL,
    PurposeName          NVARCHAR(100)  NOT NULL,
    NameHindi            NVARCHAR(100)  NULL,
    DefaultLeaveTypeID   INT            NULL CONSTRAINT FK_AppLeavePurposeMaster_AppLeaveTypeMaster REFERENCES dbo.AppLeaveTypeMaster (LeaveTypeID),
    RequiresEligibility  BIT            NOT NULL CONSTRAINT DF_AppLeavePurposeMaster_RequiresEligibility DEFAULT (0),
    AllowsAttachment     BIT            NOT NULL CONSTRAINT DF_AppLeavePurposeMaster_AllowsAttachment DEFAULT (0),
    AttachmentRestricted BIT            NOT NULL CONSTRAINT DF_AppLeavePurposeMaster_AttachmentRestricted DEFAULT (0),  -- medical
    ShowMarriageFor      BIT            NOT NULL CONSTRAINT DF_AppLeavePurposeMaster_ShowMarriageFor DEFAULT (0),
    SortOrder            INT            NOT NULL CONSTRAINT DF_AppLeavePurposeMaster_SortOrder DEFAULT (0),
    IsActive             BIT            NOT NULL CONSTRAINT DF_AppLeavePurposeMaster_IsActive DEFAULT (1),
    CreatedUtc           DATETIME2(3)   NOT NULL CONSTRAINT DF_AppLeavePurposeMaster_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedUtc           DATETIME2(3)   NULL,
    CONSTRAINT UX_AppLeavePurposeMaster_PurposeCode UNIQUE (PurposeCode)
);
GO

-- ---------------------------------------------------------------- Eligibility (HR-maintained; e.g. maternity shown only when eligible)
IF OBJECT_ID(N'dbo.AppLeaveEligibility', N'U') IS NULL
CREATE TABLE dbo.AppLeaveEligibility
(
    EmployeeID      INT            NOT NULL CONSTRAINT FK_AppLeaveEligibility_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    PurposeID       INT            NOT NULL CONSTRAINT FK_AppLeaveEligibility_AppLeavePurposeMaster REFERENCES dbo.AppLeavePurposeMaster (PurposeID),
    IsEligible      BIT            NOT NULL,
    SetByEmployeeID INT            NULL CONSTRAINT FK_AppLeaveEligibility_AppEmployee_SetBy REFERENCES dbo.AppEmployee (EmployeeID),
    SetUtc          DATETIME2(3)   NOT NULL CONSTRAINT DF_AppLeaveEligibility_SetUtc DEFAULT (SYSUTCDATETIME()),
    Remarks         NVARCHAR(500)  NULL,
    CONSTRAINT PK_AppLeaveEligibility PRIMARY KEY (EmployeeID, PurposeID)
);
GO

-- ---------------------------------------------------------------- Policy per leave type (NULL limit = no limit)
IF OBJECT_ID(N'dbo.AppLeavePolicy', N'U') IS NULL
CREATE TABLE dbo.AppLeavePolicy
(
    LeaveTypeID                 INT          NOT NULL CONSTRAINT PK_AppLeavePolicy PRIMARY KEY
                                                      CONSTRAINT FK_AppLeavePolicy_AppLeaveTypeMaster REFERENCES dbo.AppLeaveTypeMaster (LeaveTypeID),
    MaxDaysPerRequest           DECIMAL(5,1) NULL,
    MinAdvanceDays              INT          NULL,
    AllowBackdated              BIT          NOT NULL CONSTRAINT DF_AppLeavePolicy_AllowBackdated DEFAULT (0),
    BackdatedMaxDays            INT          NULL,
    RequiresAttachmentAfterDays DECIMAL(5,1) NULL,
    AllowNegativeBalance        BIT          NOT NULL CONSTRAINT DF_AppLeavePolicy_AllowNegativeBalance DEFAULT (0),
    UpdatedUtc                  DATETIME2(3) NOT NULL CONSTRAINT DF_AppLeavePolicy_UpdatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedByEmployeeID         INT          NULL CONSTRAINT FK_AppLeavePolicy_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    CONSTRAINT CK_AppLeavePolicy_Limits CHECK ((MaxDaysPerRequest IS NULL OR MaxDaysPerRequest > 0)
                                           AND (MinAdvanceDays IS NULL OR MinAdvanceDays >= 0)
                                           AND (BackdatedMaxDays IS NULL OR BackdatedMaxDays >= 0)
                                           AND (RequiresAttachmentAfterDays IS NULL OR RequiresAttachmentAfterDays > 0))
);
GO

-- ---------------------------------------------------------------- Holidays (DepartmentID/UnitID NULL = applies to everyone)
IF OBJECT_ID(N'dbo.AppHolidayCalendar', N'U') IS NULL
CREATE TABLE dbo.AppHolidayCalendar
(
    HolidayID           INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppHolidayCalendar PRIMARY KEY,
    HolidayDate         DATE           NOT NULL,
    Name                NVARCHAR(150)  NOT NULL,
    NameHindi           NVARCHAR(150)  NULL,
    DepartmentID        INT            NULL CONSTRAINT FK_AppHolidayCalendar_AppDepartment REFERENCES dbo.AppDepartment (DepartmentID),
    UnitID              INT            NULL CONSTRAINT FK_AppHolidayCalendar_AppUnit REFERENCES dbo.AppUnit (UnitID),
    IsActive            BIT            NOT NULL CONSTRAINT DF_AppHolidayCalendar_IsActive DEFAULT (1),
    CreatedUtc          DATETIME2(3)   NOT NULL CONSTRAINT DF_AppHolidayCalendar_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    CreatedByEmployeeID INT            NULL CONSTRAINT FK_AppHolidayCalendar_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppHolidayCalendar_Date_Scope' AND object_id = OBJECT_ID(N'dbo.AppHolidayCalendar'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_AppHolidayCalendar_Date_Scope ON dbo.AppHolidayCalendar (HolidayDate, DepartmentID, UnitID) WHERE IsActive = 1;
GO

-- ---------------------------------------------------------------- Leave requests (client GUID + RowNo clustered)
IF OBJECT_ID(N'dbo.AppLeaveRequest', N'U') IS NULL
CREATE TABLE dbo.AppLeaveRequest
(
    LeaveRequestID       UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_AppLeaveRequest PRIMARY KEY NONCLUSTERED,
    RowNo                BIGINT IDENTITY(1,1) NOT NULL,
    EmployeeID           INT              NOT NULL CONSTRAINT FK_AppLeaveRequest_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    LeaveKind            TINYINT          NOT NULL,
    LeaveTypeID          INT              NOT NULL CONSTRAINT FK_AppLeaveRequest_AppLeaveTypeMaster REFERENCES dbo.AppLeaveTypeMaster (LeaveTypeID),
    PurposeID            INT              NOT NULL CONSTRAINT FK_AppLeaveRequest_AppLeavePurposeMaster REFERENCES dbo.AppLeavePurposeMaster (PurposeID),
    MarriageFor          TINYINT          NULL,
    FromDateLocal        DATE             NOT NULL,
    ToDateLocal          DATE             NOT NULL,
    FromTimeLocal        TIME(0)          NULL,
    ToTimeLocal          TIME(0)          NULL,
    DurationMinutes      INT              NULL,
    DayCount             DECIMAL(5,1)     NULL,
    WorkingDayCount      DECIMAL(5,1)     NULL,
    Remarks              NVARCHAR(1000)   NULL,
    Status               TINYINT          NOT NULL CONSTRAINT DF_AppLeaveRequest_Status DEFAULT (2),
    CurrentLevel         TINYINT          NOT NULL CONSTRAINT DF_AppLeaveRequest_CurrentLevel DEFAULT (1),
    RequiredLevels       TINYINT          NOT NULL CONSTRAINT DF_AppLeaveRequest_RequiredLevels DEFAULT (1),
    ApplicationDateLocal DATE             NOT NULL,
    DeviceCreatedUtc     DATETIME2(3)     NULL,
    ServerReceivedUtc    DATETIME2(3)     NOT NULL CONSTRAINT DF_AppLeaveRequest_ServerReceivedUtc DEFAULT (SYSUTCDATETIME()),
    DeviceID             UNIQUEIDENTIFIER NULL,
    ManagerAtSubmit      INT              NULL CONSTRAINT FK_AppLeaveRequest_AppEmployee_Manager REFERENCES dbo.AppEmployee (EmployeeID),
    DepartmentAtSubmit   INT              NULL CONSTRAINT FK_AppLeaveRequest_AppDepartment REFERENCES dbo.AppDepartment (DepartmentID),
    DecidedUtc           DATETIME2(3)     NULL,
    UpdatedUtc           DATETIME2(3)     NULL,
    RowVer               ROWVERSION       NOT NULL,
    CONSTRAINT CK_AppLeaveRequest_LeaveKind CHECK (LeaveKind IN (1, 2)),
    CONSTRAINT CK_AppLeaveRequest_MarriageFor CHECK (MarriageFor IS NULL OR MarriageFor BETWEEN 1 AND 3),
    CONSTRAINT CK_AppLeaveRequest_Status CHECK (Status BETWEEN 2 AND 6),
    CONSTRAINT CK_AppLeaveRequest_Dates CHECK (ToDateLocal >= FromDateLocal),
    CONSTRAINT CK_AppLeaveRequest_Short CHECK (LeaveKind <> 1 OR (FromTimeLocal IS NOT NULL AND ToTimeLocal IS NOT NULL
                                                                  AND ToTimeLocal > FromTimeLocal AND ToDateLocal = FromDateLocal)),
    CONSTRAINT CK_AppLeaveRequest_FullDay CHECK (LeaveKind <> 2 OR ((DayCount IS NULL OR DayCount >= 1) AND FromTimeLocal IS NULL AND ToTimeLocal IS NULL)),
    CONSTRAINT CK_AppLeaveRequest_Counts CHECK ((DurationMinutes IS NULL OR DurationMinutes > 0) AND (WorkingDayCount IS NULL OR WorkingDayCount >= 0)),
    CONSTRAINT CK_AppLeaveRequest_Levels CHECK (RequiredLevels BETWEEN 1 AND 3 AND CurrentLevel BETWEEN 1 AND RequiredLevels)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppLeaveRequest_RowNo' AND object_id = OBJECT_ID(N'dbo.AppLeaveRequest'))
    CREATE UNIQUE CLUSTERED INDEX UX_AppLeaveRequest_RowNo ON dbo.AppLeaveRequest (RowNo);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppLeaveRequest_EmployeeID_Dates' AND object_id = OBJECT_ID(N'dbo.AppLeaveRequest'))
    CREATE NONCLUSTERED INDEX IX_AppLeaveRequest_EmployeeID_Dates ON dbo.AppLeaveRequest (EmployeeID, FromDateLocal, ToDateLocal)
        INCLUDE (Status, LeaveKind, FromTimeLocal, ToTimeLocal, LeaveTypeID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppLeaveRequest_Pending' AND object_id = OBJECT_ID(N'dbo.AppLeaveRequest'))
    CREATE NONCLUSTERED INDEX IX_AppLeaveRequest_Pending ON dbo.AppLeaveRequest (ServerReceivedUtc)
        INCLUDE (EmployeeID, CurrentLevel, RequiredLevels, ManagerAtSubmit, DepartmentAtSubmit, Status) WHERE Status IN (2, 6);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppLeaveRequest_FromDateLocal' AND object_id = OBJECT_ID(N'dbo.AppLeaveRequest'))
    CREATE NONCLUSTERED INDEX IX_AppLeaveRequest_FromDateLocal ON dbo.AppLeaveRequest (FromDateLocal, ToDateLocal) INCLUDE (EmployeeID, Status, LeaveKind);
GO

-- ---------------------------------------------------------------- Approval decisions (idempotent by DecisionIntentID)
IF OBJECT_ID(N'dbo.AppLeaveApproval', N'U') IS NULL
CREATE TABLE dbo.AppLeaveApproval
(
    LeaveApprovalID    BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppLeaveApproval PRIMARY KEY,
    LeaveRequestID     UNIQUEIDENTIFIER NOT NULL CONSTRAINT FK_AppLeaveApproval_AppLeaveRequest REFERENCES dbo.AppLeaveRequest (LeaveRequestID),
    Level              TINYINT          NOT NULL,
    ApproverEmployeeID INT              NOT NULL CONSTRAINT FK_AppLeaveApproval_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    Decision           TINYINT          NOT NULL,
    Remarks            NVARCHAR(1000)   NULL,
    DecisionIntentID   UNIQUEIDENTIFIER NOT NULL,   -- client id (portal generates one) ⇒ idempotent
    DeviceDecisionUtc  DATETIME2(3)     NULL,
    DecidedUtc         DATETIME2(3)     NOT NULL CONSTRAINT DF_AppLeaveApproval_DecidedUtc DEFAULT (SYSUTCDATETIME()),
    DeviceID           UNIQUEIDENTIFIER NULL,
    IpAddress          VARCHAR(45)      NULL,
    CONSTRAINT UX_AppLeaveApproval_DecisionIntentID UNIQUE (DecisionIntentID),
    CONSTRAINT CK_AppLeaveApproval_Level CHECK (Level BETWEEN 1 AND 3),
    CONSTRAINT CK_AppLeaveApproval_Decision CHECK (Decision BETWEEN 1 AND 5),
    CONSTRAINT CK_AppLeaveApproval_Remarks CHECK (Decision NOT IN (2, 3, 4, 5) OR (Remarks IS NOT NULL AND LEN(Remarks) > 0))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppLeaveApproval_LeaveRequestID' AND object_id = OBJECT_ID(N'dbo.AppLeaveApproval'))
    CREATE NONCLUSTERED INDEX IX_AppLeaveApproval_LeaveRequestID ON dbo.AppLeaveApproval (LeaveRequestID, Level, DecidedUtc) INCLUDE (Decision, ApproverEmployeeID);
-- At most one final decision (approve/reject/override) per request and level ⇒ no double approval.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppLeaveApproval_FinalPerLevel' AND object_id = OBJECT_ID(N'dbo.AppLeaveApproval'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_AppLeaveApproval_FinalPerLevel ON dbo.AppLeaveApproval (LeaveRequestID, Level) WHERE Decision IN (1, 2, 4, 5);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppLeaveApproval_ApproverEmployeeID_DecidedUtc' AND object_id = OBJECT_ID(N'dbo.AppLeaveApproval'))
    CREATE NONCLUSTERED INDEX IX_AppLeaveApproval_ApproverEmployeeID_DecidedUtc ON dbo.AppLeaveApproval (ApproverEmployeeID, DecidedUtc);
GO

-- ---------------------------------------------------------------- Explicit approvers (otherwise level n = n-th manager up the chain)
-- EmployeeID set = that employee; DepartmentID set = everyone in the department; both NULL = organisation-wide default.
IF OBJECT_ID(N'dbo.AppLeaveApprovalHierarchy', N'U') IS NULL
CREATE TABLE dbo.AppLeaveApprovalHierarchy
(
    LeaveApprovalHierarchyID INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppLeaveApprovalHierarchy PRIMARY KEY,
    EmployeeID               INT          NULL CONSTRAINT FK_AppLeaveApprovalHierarchy_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    DepartmentID             INT          NULL CONSTRAINT FK_AppLeaveApprovalHierarchy_AppDepartment REFERENCES dbo.AppDepartment (DepartmentID),
    Level                    TINYINT      NOT NULL,
    ApproverEmployeeID       INT          NOT NULL CONSTRAINT FK_AppLeaveApprovalHierarchy_AppEmployee_Approver REFERENCES dbo.AppEmployee (EmployeeID),
    IsActive                 BIT          NOT NULL CONSTRAINT DF_AppLeaveApprovalHierarchy_IsActive DEFAULT (1),
    CreatedUtc               DATETIME2(3) NOT NULL CONSTRAINT DF_AppLeaveApprovalHierarchy_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    CreatedByEmployeeID      INT          NULL CONSTRAINT FK_AppLeaveApprovalHierarchy_AppEmployee_Creator REFERENCES dbo.AppEmployee (EmployeeID),
    UpdatedUtc               DATETIME2(3) NULL,
    CONSTRAINT CK_AppLeaveApprovalHierarchy_Level CHECK (Level BETWEEN 1 AND 3),
    CONSTRAINT CK_AppLeaveApprovalHierarchy_Target CHECK (EmployeeID IS NULL OR DepartmentID IS NULL),
    CONSTRAINT CK_AppLeaveApprovalHierarchy_NotSelf CHECK (EmployeeID IS NULL OR EmployeeID <> ApproverEmployeeID)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppLeaveApprovalHierarchy_Employee_Level' AND object_id = OBJECT_ID(N'dbo.AppLeaveApprovalHierarchy'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_AppLeaveApprovalHierarchy_Employee_Level ON dbo.AppLeaveApprovalHierarchy (EmployeeID, Level)
        INCLUDE (ApproverEmployeeID) WHERE EmployeeID IS NOT NULL AND IsActive = 1;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppLeaveApprovalHierarchy_Department_Level' AND object_id = OBJECT_ID(N'dbo.AppLeaveApprovalHierarchy'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_AppLeaveApprovalHierarchy_Department_Level ON dbo.AppLeaveApprovalHierarchy (DepartmentID, Level)
        INCLUDE (ApproverEmployeeID) WHERE DepartmentID IS NOT NULL AND IsActive = 1;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppLeaveApprovalHierarchy_Default_Level' AND object_id = OBJECT_ID(N'dbo.AppLeaveApprovalHierarchy'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_AppLeaveApprovalHierarchy_Default_Level ON dbo.AppLeaveApprovalHierarchy (Level)
        INCLUDE (ApproverEmployeeID) WHERE EmployeeID IS NULL AND DepartmentID IS NULL AND IsActive = 1;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppLeaveApprovalHierarchy_ApproverEmployeeID' AND object_id = OBJECT_ID(N'dbo.AppLeaveApprovalHierarchy'))
    CREATE NONCLUSTERED INDEX IX_AppLeaveApprovalHierarchy_ApproverEmployeeID ON dbo.AppLeaveApprovalHierarchy (ApproverEmployeeID) WHERE IsActive = 1;
GO

-- ---------------------------------------------------------------- Balances (opening per year) + ledger
IF OBJECT_ID(N'dbo.AppLeaveBalance', N'U') IS NULL
CREATE TABLE dbo.AppLeaveBalance
(
    EmployeeID          INT          NOT NULL CONSTRAINT FK_AppLeaveBalance_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    LeaveTypeID         INT          NOT NULL CONSTRAINT FK_AppLeaveBalance_AppLeaveTypeMaster REFERENCES dbo.AppLeaveTypeMaster (LeaveTypeID),
    PeriodYear          SMALLINT     NOT NULL,
    OpeningDays         DECIMAL(6,2) NOT NULL,
    Source              VARCHAR(10)  NOT NULL CONSTRAINT DF_AppLeaveBalance_Source DEFAULT ('HR'),
    UpdatedUtc          DATETIME2(3) NOT NULL CONSTRAINT DF_AppLeaveBalance_UpdatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedByEmployeeID INT          NULL CONSTRAINT FK_AppLeaveBalance_AppEmployee_Updater REFERENCES dbo.AppEmployee (EmployeeID),
    CONSTRAINT PK_AppLeaveBalance PRIMARY KEY (EmployeeID, LeaveTypeID, PeriodYear),
    CONSTRAINT CK_AppLeaveBalance_Source CHECK (Source IN ('HR', 'ERP')),
    CONSTRAINT CK_AppLeaveBalance_PeriodYear CHECK (PeriodYear BETWEEN 2000 AND 2100)
);
GO

-- Days: Debit < 0, Reversal > 0 (Available = OpeningDays + SUM(Days)). Append-only (DENY UPDATE/DELETE in 0026).
IF OBJECT_ID(N'dbo.AppLeaveBalanceLedger', N'U') IS NULL
CREATE TABLE dbo.AppLeaveBalanceLedger
(
    EntryID             BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppLeaveBalanceLedger PRIMARY KEY,
    EmployeeID          INT              NOT NULL CONSTRAINT FK_AppLeaveBalanceLedger_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    LeaveTypeID         INT              NOT NULL CONSTRAINT FK_AppLeaveBalanceLedger_AppLeaveTypeMaster REFERENCES dbo.AppLeaveTypeMaster (LeaveTypeID),
    PeriodYear          SMALLINT         NOT NULL,
    Days                DECIMAL(6,2)     NOT NULL,
    EntryType           VARCHAR(20)      NOT NULL,
    LeaveRequestID      UNIQUEIDENTIFIER NULL CONSTRAINT FK_AppLeaveBalanceLedger_AppLeaveRequest REFERENCES dbo.AppLeaveRequest (LeaveRequestID),
    Reason              NVARCHAR(500)    NULL,
    CreatedByEmployeeID INT              NULL CONSTRAINT FK_AppLeaveBalanceLedger_AppEmployee_Creator REFERENCES dbo.AppEmployee (EmployeeID),
    CreatedUtc          DATETIME2(3)     NOT NULL CONSTRAINT DF_AppLeaveBalanceLedger_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_AppLeaveBalanceLedger_EntryType CHECK (EntryType IN ('Opening', 'Debit', 'Reversal', 'Adjustment')),
    CONSTRAINT CK_AppLeaveBalanceLedger_Sign CHECK ((EntryType = 'Debit' AND Days < 0) OR (EntryType = 'Reversal' AND Days > 0)
                                                    OR EntryType IN ('Opening', 'Adjustment')),
    CONSTRAINT CK_AppLeaveBalanceLedger_Request CHECK (EntryType NOT IN ('Debit', 'Reversal') OR LeaveRequestID IS NOT NULL),
    CONSTRAINT CK_AppLeaveBalanceLedger_PeriodYear CHECK (PeriodYear BETWEEN 2000 AND 2100)
);
GO
-- No double deduction / reversal: one row per (request, entry type, period year). PeriodYear is part of the key only so
-- that a leave spanning a year boundary can debit both years once each.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppLeaveBalanceLedger_Request_EntryType' AND object_id = OBJECT_ID(N'dbo.AppLeaveBalanceLedger'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_AppLeaveBalanceLedger_Request_EntryType ON dbo.AppLeaveBalanceLedger (LeaveRequestID, EntryType, PeriodYear)
        WHERE LeaveRequestID IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppLeaveBalanceLedger_Employee_Type_Year' AND object_id = OBJECT_ID(N'dbo.AppLeaveBalanceLedger'))
    CREATE NONCLUSTERED INDEX IX_AppLeaveBalanceLedger_Employee_Type_Year ON dbo.AppLeaveBalanceLedger (EmployeeID, LeaveTypeID, PeriodYear) INCLUDE (Days, EntryType);
GO

-- ---------------------------------------------------------------- Attachments (evidence-store reference; medical ⇒ Restricted)
IF OBJECT_ID(N'dbo.AppLeaveAttachment', N'U') IS NULL
CREATE TABLE dbo.AppLeaveAttachment
(
    LeaveAttachmentID    UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_AppLeaveAttachment PRIMARY KEY NONCLUSTERED,
    RowNo                BIGINT IDENTITY(1,1) NOT NULL,
    LeaveRequestID       UNIQUEIDENTIFIER NOT NULL CONSTRAINT FK_AppLeaveAttachment_AppLeaveRequest REFERENCES dbo.AppLeaveRequest (LeaveRequestID),
    EmployeeID           INT              NOT NULL CONSTRAINT FK_AppLeaveAttachment_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    StoragePath          NVARCHAR(400)    NOT NULL,   -- relative path in the evidence store (never a blob / URL)
    Sha256               CHAR(64)         NOT NULL,
    SizeBytes            BIGINT           NOT NULL,
    ContentType          VARCHAR(100)     NOT NULL,
    OriginalFileName     NVARCHAR(260)    NULL,
    Restricted           BIT              NOT NULL CONSTRAINT DF_AppLeaveAttachment_Restricted DEFAULT (0),  -- visible only to leave.admin + the employee
    UploadedUtc          DATETIME2(3)     NOT NULL CONSTRAINT DF_AppLeaveAttachment_UploadedUtc DEFAULT (SYSUTCDATETIME()),
    UploadedByEmployeeID INT              NULL CONSTRAINT FK_AppLeaveAttachment_AppEmployee_Uploader REFERENCES dbo.AppEmployee (EmployeeID),
    DeletedUtc           DATETIME2(3)     NULL,
    CONSTRAINT CK_AppLeaveAttachment_Sha256 CHECK (LEN(Sha256) = 64 AND Sha256 COLLATE Latin1_General_BIN NOT LIKE '%[^0-9a-f]%'),
    CONSTRAINT CK_AppLeaveAttachment_SizeBytes CHECK (SizeBytes > 0),
    CONSTRAINT CK_AppLeaveAttachment_StoragePath CHECK (StoragePath NOT LIKE N'%..%' AND StoragePath NOT LIKE N'%:%')
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppLeaveAttachment_RowNo' AND object_id = OBJECT_ID(N'dbo.AppLeaveAttachment'))
    CREATE UNIQUE CLUSTERED INDEX UX_AppLeaveAttachment_RowNo ON dbo.AppLeaveAttachment (RowNo);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppLeaveAttachment_LeaveRequestID' AND object_id = OBJECT_ID(N'dbo.AppLeaveAttachment'))
    CREATE NONCLUSTERED INDEX IX_AppLeaveAttachment_LeaveRequestID ON dbo.AppLeaveAttachment (LeaveRequestID) INCLUDE (Restricted, DeletedUtc);
GO

-- ---------------------------------------------------------------- Leave audit (status transitions, append-only)
IF OBJECT_ID(N'dbo.AppLeaveAudit', N'U') IS NULL
CREATE TABLE dbo.AppLeaveAudit
(
    LeaveAuditID   BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppLeaveAudit PRIMARY KEY,
    LeaveRequestID UNIQUEIDENTIFIER NOT NULL CONSTRAINT FK_AppLeaveAudit_AppLeaveRequest REFERENCES dbo.AppLeaveRequest (LeaveRequestID),
    Action         VARCHAR(30)      NOT NULL,   -- Submitted|LevelApproved|Approved|Rejected|ClarificationRequested|ClarificationResponded|Withdrawn|HrOverrideApproved|HrOverrideRejected|AttachmentAdded
    FromStatus     TINYINT          NULL,
    ToStatus       TINYINT          NOT NULL,
    Level          TINYINT          NULL,
    ByEmployeeID   INT              NULL CONSTRAINT FK_AppLeaveAudit_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    Remarks        NVARCHAR(1000)   NULL,
    DeviceID       UNIQUEIDENTIFIER NULL,
    IpAddress      VARCHAR(45)      NULL,
    OccurredUtc    DATETIME2(3)     NOT NULL CONSTRAINT DF_AppLeaveAudit_OccurredUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_AppLeaveAudit_ToStatus CHECK (ToStatus BETWEEN 2 AND 6),
    CONSTRAINT CK_AppLeaveAudit_FromStatus CHECK (FromStatus IS NULL OR FromStatus BETWEEN 2 AND 6)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppLeaveAudit_LeaveRequestID_OccurredUtc' AND object_id = OBJECT_ID(N'dbo.AppLeaveAudit'))
    CREATE NONCLUSTERED INDEX IX_AppLeaveAudit_LeaveRequestID_OccurredUtc ON dbo.AppLeaveAudit (LeaveRequestID, OccurredUtc);
GO

IF OBJECT_ID(N'dbo.TR_AppLeaveAudit_BlockModify', N'TR') IS NOT NULL DROP TRIGGER dbo.TR_AppLeaveAudit_BlockModify;
GO
CREATE TRIGGER dbo.TR_AppLeaveAudit_BlockModify ON dbo.AppLeaveAudit
INSTEAD OF UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50250, N'AppLeaveAudit is append-only: UPDATE and DELETE are not permitted.', 1;
END;
GO
