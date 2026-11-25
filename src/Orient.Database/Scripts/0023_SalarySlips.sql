-- =====================================================================================================
-- 0023_SalarySlips.sql  —  Enterprise module M3: employee HR identifiers, salary slips (versioned files),
-- import batches/items, verification audit, access grants, access audit, missing-slips report.
-- Table script (apply once). SQL Server 2014 (compatibility level 120). Idempotent: safe to re-run.
-- Binding design: docs/ENTERPRISE_MODULES_DESIGN.md §5.
--   * PDFs are NEVER stored in SQL: FileReference = relative path under SalarySlipStorage:RootPath (no URL, no drive, no "..").
--   * The verification audit NEVER stores the submitted values (card number / DOB / DOJ), only the outcome.
--   * Access grants store only the SHA-256 of the 256-bit grant token.
--   * Spec "AppSalarySlipSettings" ≡ AppSettings keys SalarySlip* (seeded in 0025) — no separate table.
--   * Report role: column-level DENY on CardNumber / DateOfBirthLocal / CardNumberRef / file names (0026).
--   FileStatus: 1 Available 2 Withdrawn 3 Damaged.
-- Error numbers 50260-50269.
-- =====================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- ---------------------------------------------------------------- AppEmployee HR identifiers (set only via portal, audited without values)
IF COL_LENGTH(N'dbo.AppEmployee', N'CardNumber') IS NULL
    ALTER TABLE dbo.AppEmployee ADD CardNumber NVARCHAR(30) NULL;
IF COL_LENGTH(N'dbo.AppEmployee', N'DateOfBirthLocal') IS NULL
    ALTER TABLE dbo.AppEmployee ADD DateOfBirthLocal DATE NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppEmployee_CardNumber' AND object_id = OBJECT_ID(N'dbo.AppEmployee'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_AppEmployee_CardNumber ON dbo.AppEmployee (CardNumber) WHERE CardNumber IS NOT NULL;
GO

-- ---------------------------------------------------------------- Import batches
IF OBJECT_ID(N'dbo.AppSalarySlipImportBatch', N'U') IS NULL
CREATE TABLE dbo.AppSalarySlipImportBatch
(
    BatchID           INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppSalarySlipImportBatch PRIMARY KEY,
    StartedUtc        DATETIME2(3)   NOT NULL CONSTRAINT DF_AppSalarySlipImportBatch_StartedUtc DEFAULT (SYSUTCDATETIME()),
    FinishedUtc       DATETIME2(3)   NULL,
    ByEmployeeID      INT            NOT NULL CONSTRAINT FK_AppSalarySlipImportBatch_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    SourceDescription NVARCHAR(400)  NULL,   -- e.g. "zip upload slips_2026-10.zip" / "server folder"
    Total             INT            NOT NULL CONSTRAINT DF_AppSalarySlipImportBatch_Total DEFAULT (0),
    Imported          INT            NOT NULL CONSTRAINT DF_AppSalarySlipImportBatch_Imported DEFAULT (0),
    Duplicates        INT            NOT NULL CONSTRAINT DF_AppSalarySlipImportBatch_Duplicates DEFAULT (0),
    Invalid           INT            NOT NULL CONSTRAINT DF_AppSalarySlipImportBatch_Invalid DEFAULT (0),
    Unmapped          INT            NOT NULL CONSTRAINT DF_AppSalarySlipImportBatch_Unmapped DEFAULT (0),
    Replaced          INT            NOT NULL CONSTRAINT DF_AppSalarySlipImportBatch_Replaced DEFAULT (0),
    CONSTRAINT CK_AppSalarySlipImportBatch_Counts CHECK (Total >= 0 AND Imported >= 0 AND Duplicates >= 0 AND Invalid >= 0 AND Unmapped >= 0 AND Replaced >= 0)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppSalarySlipImportBatch_StartedUtc' AND object_id = OBJECT_ID(N'dbo.AppSalarySlipImportBatch'))
    CREATE NONCLUSTERED INDEX IX_AppSalarySlipImportBatch_StartedUtc ON dbo.AppSalarySlipImportBatch (StartedUtc DESC);
GO

-- ---------------------------------------------------------------- Salary slips (one per employee and month)
IF OBJECT_ID(N'dbo.AppSalarySlip', N'U') IS NULL
CREATE TABLE dbo.AppSalarySlip
(
    SalarySlipID         INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppSalarySlip PRIMARY KEY,
    EmployeeID           INT            NOT NULL CONSTRAINT FK_AppSalarySlip_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    CardNumberRef        NVARCHAR(30)   NULL,     -- card number the file was mapped by (HR identifier)
    SalaryYear           SMALLINT       NOT NULL,
    SalaryMonth          TINYINT        NOT NULL,
    CurrentVersionID     INT            NULL,     -- FK added below (circular reference)
    FileStatus           TINYINT        NOT NULL CONSTRAINT DF_AppSalarySlip_FileStatus DEFAULT (1),
    CreatedUtc           DATETIME2(3)   NOT NULL CONSTRAINT DF_AppSalarySlip_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    UploadedByEmployeeID INT            NULL CONSTRAINT FK_AppSalarySlip_AppEmployee_Uploader REFERENCES dbo.AppEmployee (EmployeeID),
    UpdatedUtc           DATETIME2(3)   NULL,
    CONSTRAINT UX_AppSalarySlip_Employee_Month UNIQUE (EmployeeID, SalaryYear, SalaryMonth),
    CONSTRAINT CK_AppSalarySlip_SalaryYear CHECK (SalaryYear BETWEEN 2000 AND 2100),
    CONSTRAINT CK_AppSalarySlip_SalaryMonth CHECK (SalaryMonth BETWEEN 1 AND 12),
    CONSTRAINT CK_AppSalarySlip_FileStatus CHECK (FileStatus BETWEEN 1 AND 3)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppSalarySlip_Month' AND object_id = OBJECT_ID(N'dbo.AppSalarySlip'))
    CREATE NONCLUSTERED INDEX IX_AppSalarySlip_Month ON dbo.AppSalarySlip (SalaryYear, SalaryMonth) INCLUDE (EmployeeID, FileStatus);
GO

-- ---------------------------------------------------------------- File versions (same month re-import ⇒ new version, old kept)
IF OBJECT_ID(N'dbo.AppSalarySlipFileVersion', N'U') IS NULL
CREATE TABLE dbo.AppSalarySlipFileVersion
(
    VersionID           INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppSalarySlipFileVersion PRIMARY KEY,
    SalarySlipID        INT            NOT NULL CONSTRAINT FK_AppSalarySlipFileVersion_AppSalarySlip REFERENCES dbo.AppSalarySlip (SalarySlipID),
    FileReference       NVARCHAR(400)  NOT NULL,
    FileSha256          CHAR(64)       NOT NULL,
    SizeBytes           BIGINT         NOT NULL,
    ImportBatchID       INT            NULL CONSTRAINT FK_AppSalarySlipFileVersion_AppSalarySlipImportBatch REFERENCES dbo.AppSalarySlipImportBatch (BatchID),
    IsCurrent           BIT            NOT NULL CONSTRAINT DF_AppSalarySlipFileVersion_IsCurrent DEFAULT (1),
    CreatedUtc          DATETIME2(3)   NOT NULL CONSTRAINT DF_AppSalarySlipFileVersion_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    CreatedByEmployeeID INT            NULL CONSTRAINT FK_AppSalarySlipFileVersion_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    CONSTRAINT CK_AppSalarySlipFileVersion_FileSha256 CHECK (LEN(FileSha256) = 64 AND FileSha256 COLLATE Latin1_General_BIN NOT LIKE '%[^0-9a-f]%'),
    CONSTRAINT CK_AppSalarySlipFileVersion_SizeBytes CHECK (SizeBytes > 0),
    -- relative path only: no URL / drive (':'), no traversal, not rooted
    CONSTRAINT CK_AppSalarySlipFileVersion_FileReference CHECK (LEN(FileReference) > 0 AND FileReference NOT LIKE N'%:%'
               AND FileReference NOT LIKE N'%..%' AND FileReference NOT LIKE N'/%' AND FileReference NOT LIKE N'\%')
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppSalarySlipFileVersion_Current' AND object_id = OBJECT_ID(N'dbo.AppSalarySlipFileVersion'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_AppSalarySlipFileVersion_Current ON dbo.AppSalarySlipFileVersion (SalarySlipID) WHERE IsCurrent = 1;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppSalarySlipFileVersion_SalarySlipID' AND object_id = OBJECT_ID(N'dbo.AppSalarySlipFileVersion'))
    CREATE NONCLUSTERED INDEX IX_AppSalarySlipFileVersion_SalarySlipID ON dbo.AppSalarySlipFileVersion (SalarySlipID, CreatedUtc);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppSalarySlipFileVersion_FileSha256' AND object_id = OBJECT_ID(N'dbo.AppSalarySlipFileVersion'))
    CREATE NONCLUSTERED INDEX IX_AppSalarySlipFileVersion_FileSha256 ON dbo.AppSalarySlipFileVersion (FileSha256) INCLUDE (SalarySlipID);
GO
IF OBJECT_ID(N'dbo.FK_AppSalarySlip_AppSalarySlipFileVersion', N'F') IS NULL
    ALTER TABLE dbo.AppSalarySlip ADD CONSTRAINT FK_AppSalarySlip_AppSalarySlipFileVersion FOREIGN KEY (CurrentVersionID) REFERENCES dbo.AppSalarySlipFileVersion (VersionID);
GO

-- ---------------------------------------------------------------- Import items
IF OBJECT_ID(N'dbo.AppSalarySlipImportItem', N'U') IS NULL
CREATE TABLE dbo.AppSalarySlipImportItem
(
    ItemID       BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppSalarySlipImportItem PRIMARY KEY,
    BatchID      INT            NOT NULL CONSTRAINT FK_AppSalarySlipImportItem_AppSalarySlipImportBatch REFERENCES dbo.AppSalarySlipImportBatch (BatchID),
    FileName     NVARCHAR(260)  NOT NULL,
    Outcome      VARCHAR(20)    NOT NULL,
    EmployeeID   INT            NULL CONSTRAINT FK_AppSalarySlipImportItem_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    SalarySlipID INT            NULL CONSTRAINT FK_AppSalarySlipImportItem_AppSalarySlip REFERENCES dbo.AppSalarySlip (SalarySlipID),
    FileSha256   CHAR(64)       NULL,
    Details      NVARCHAR(1000) NULL,
    CreatedUtc   DATETIME2(3)   NOT NULL CONSTRAINT DF_AppSalarySlipImportItem_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_AppSalarySlipImportItem_Outcome CHECK (Outcome IN ('Imported', 'Replaced', 'DuplicateFile', 'DuplicateMonth', 'InvalidPdf',
               'Damaged', 'UnmappedCard', 'BadName'))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppSalarySlipImportItem_BatchID' AND object_id = OBJECT_ID(N'dbo.AppSalarySlipImportItem'))
    CREATE NONCLUSTERED INDEX IX_AppSalarySlipImportItem_BatchID ON dbo.AppSalarySlipImportItem (BatchID, Outcome);
GO

-- ---------------------------------------------------------------- Verification attempts (never the submitted values)
IF OBJECT_ID(N'dbo.AppSalarySlipVerificationAudit', N'U') IS NULL
CREATE TABLE dbo.AppSalarySlipVerificationAudit
(
    VerificationAuditID BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppSalarySlipVerificationAudit PRIMARY KEY,
    EmployeeID          INT              NOT NULL CONSTRAINT FK_AppSalarySlipVerificationAudit_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    DeviceID            UNIQUEIDENTIFIER NULL,
    SessionID           UNIQUEIDENTIFIER NULL,
    AttemptUtc          DATETIME2(3)     NOT NULL CONSTRAINT DF_AppSalarySlipVerificationAudit_AttemptUtc DEFAULT (SYSUTCDATETIME()),
    Result              VARCHAR(10)      NOT NULL,   -- Success|Failure|Locked
    FailureReason       VARCHAR(30)      NULL,       -- internal only
    IpAddress           VARCHAR(45)      NULL,
    CONSTRAINT CK_AppSalarySlipVerificationAudit_Result CHECK (Result IN ('Success', 'Failure', 'Locked')),
    CONSTRAINT CK_AppSalarySlipVerificationAudit_FailureReason CHECK (FailureReason IS NULL OR FailureReason IN ('CardMismatch', 'DobMismatch', 'DojMismatch', 'NoHrData', 'Locked'))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppSalarySlipVerificationAudit_EmployeeID_AttemptUtc' AND object_id = OBJECT_ID(N'dbo.AppSalarySlipVerificationAudit'))
    CREATE NONCLUSTERED INDEX IX_AppSalarySlipVerificationAudit_EmployeeID_AttemptUtc ON dbo.AppSalarySlipVerificationAudit (EmployeeID, AttemptUtc) INCLUDE (Result);
GO

-- ---------------------------------------------------------------- Access grants (hash of a random 256-bit token; bound to employee+device+session)
IF OBJECT_ID(N'dbo.AppSalarySlipAccessGrant', N'U') IS NULL
CREATE TABLE dbo.AppSalarySlipAccessGrant
(
    GrantID    UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_AppSalarySlipAccessGrant PRIMARY KEY NONCLUSTERED,
    RowNo      BIGINT IDENTITY(1,1) NOT NULL,
    EmployeeID INT              NOT NULL CONSTRAINT FK_AppSalarySlipAccessGrant_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    DeviceID   UNIQUEIDENTIFIER NULL,
    SessionID  UNIQUEIDENTIFIER NULL,
    TokenHash  CHAR(64)         NOT NULL,
    IssuedUtc  DATETIME2(3)     NOT NULL CONSTRAINT DF_AppSalarySlipAccessGrant_IssuedUtc DEFAULT (SYSUTCDATETIME()),
    ExpiresUtc DATETIME2(3)     NOT NULL,
    RevokedUtc DATETIME2(3)     NULL,
    CONSTRAINT UX_AppSalarySlipAccessGrant_TokenHash UNIQUE (TokenHash),
    CONSTRAINT CK_AppSalarySlipAccessGrant_TokenHash CHECK (LEN(TokenHash) = 64 AND TokenHash COLLATE Latin1_General_BIN NOT LIKE '%[^0-9a-f]%'),
    CONSTRAINT CK_AppSalarySlipAccessGrant_Expiry CHECK (ExpiresUtc > IssuedUtc)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppSalarySlipAccessGrant_RowNo' AND object_id = OBJECT_ID(N'dbo.AppSalarySlipAccessGrant'))
    CREATE UNIQUE CLUSTERED INDEX UX_AppSalarySlipAccessGrant_RowNo ON dbo.AppSalarySlipAccessGrant (RowNo);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppSalarySlipAccessGrant_EmployeeID_Active' AND object_id = OBJECT_ID(N'dbo.AppSalarySlipAccessGrant'))
    CREATE NONCLUSTERED INDEX IX_AppSalarySlipAccessGrant_EmployeeID_Active ON dbo.AppSalarySlipAccessGrant (EmployeeID, DeviceID, SessionID) INCLUDE (ExpiresUtc) WHERE RevokedUtc IS NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppSalarySlipAccessGrant_ExpiresUtc' AND object_id = OBJECT_ID(N'dbo.AppSalarySlipAccessGrant'))
    CREATE NONCLUSTERED INDEX IX_AppSalarySlipAccessGrant_ExpiresUtc ON dbo.AppSalarySlipAccessGrant (ExpiresUtc);
GO

-- ---------------------------------------------------------------- Access audit (List / View / Download / Denied)
IF OBJECT_ID(N'dbo.AppSalarySlipAccessAudit', N'U') IS NULL
CREATE TABLE dbo.AppSalarySlipAccessAudit
(
    AccessAuditID   BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppSalarySlipAccessAudit PRIMARY KEY,
    EmployeeID      INT              NOT NULL CONSTRAINT FK_AppSalarySlipAccessAudit_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    SalarySlipID    INT              NULL CONSTRAINT FK_AppSalarySlipAccessAudit_AppSalarySlip REFERENCES dbo.AppSalarySlip (SalarySlipID),  -- only when it belongs to the caller
    RequestedSlipID INT              NULL,       -- raw id the client asked for (no FK: may not exist / belong to someone else)
    Action          VARCHAR(20)      NOT NULL,
    Result          VARCHAR(10)      NOT NULL,   -- Success|Failure|Denied
    DeviceID        UNIQUEIDENTIFIER NULL,
    IpAddress       VARCHAR(45)      NULL,
    AtUtc           DATETIME2(3)     NOT NULL CONSTRAINT DF_AppSalarySlipAccessAudit_AtUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_AppSalarySlipAccessAudit_Action CHECK (Action IN ('List', 'View', 'Download', 'Denied')),
    CONSTRAINT CK_AppSalarySlipAccessAudit_Result CHECK (Result IN ('Success', 'Failure', 'Denied'))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppSalarySlipAccessAudit_EmployeeID_AtUtc' AND object_id = OBJECT_ID(N'dbo.AppSalarySlipAccessAudit'))
    CREATE NONCLUSTERED INDEX IX_AppSalarySlipAccessAudit_EmployeeID_AtUtc ON dbo.AppSalarySlipAccessAudit (EmployeeID, AtUtc) INCLUDE (Action, Result, SalarySlipID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppSalarySlipAccessAudit_Denied' AND object_id = OBJECT_ID(N'dbo.AppSalarySlipAccessAudit'))
    CREATE NONCLUSTERED INDEX IX_AppSalarySlipAccessAudit_Denied ON dbo.AppSalarySlipAccessAudit (AtUtc) INCLUDE (EmployeeID, RequestedSlipID) WHERE Result = 'Denied';
GO

-- ---------------------------------------------------------------- Report: missing slips
IF OBJECT_ID(N'dbo.usp_Report_SalarySlipMissing', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Report_SalarySlipMissing;
GO
/* Active employees WITH a card number but without an Available slip for @SalaryYear/@SalaryMonth.
   The card number itself is NOT returned (HasCardNumber is implied).
   Result set: EmployeeID, EmployeeCode, FullName, DepartmentID, DepartmentName, SlipStatus TINYINT NULL (NULL = no slip, 2 Withdrawn, 3 Damaged) */
CREATE PROCEDURE dbo.usp_Report_SalarySlipMissing
    @SalaryYear   SMALLINT,
    @SalaryMonth  TINYINT,
    @DepartmentID INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF @SalaryYear IS NULL OR @SalaryMonth IS NULL OR @SalaryMonth NOT BETWEEN 1 AND 12
        THROW 50260, N'usp_Report_SalarySlipMissing: valid @SalaryYear and @SalaryMonth (1-12) are required.', 1;

    SELECT e.EmployeeID, e.EmployeeCode, e.FullName, e.DepartmentID, d.DepartmentName, s.FileStatus AS SlipStatus
    FROM dbo.AppEmployee AS e
    LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
    LEFT JOIN dbo.AppSalarySlip AS s ON s.EmployeeID = e.EmployeeID AND s.SalaryYear = @SalaryYear AND s.SalaryMonth = @SalaryMonth
    WHERE e.IsActive = 1
      AND e.CardNumber IS NOT NULL
      AND (@DepartmentID IS NULL OR e.DepartmentID = @DepartmentID)
      AND (s.SalarySlipID IS NULL OR s.FileStatus <> 1)
    ORDER BY d.DepartmentName, e.EmployeeCode;
END;
GO
