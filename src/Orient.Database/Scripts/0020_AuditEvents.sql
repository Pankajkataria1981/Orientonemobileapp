-- =====================================================================================================
-- 0020_AuditEvents.sql  —  Enterprise module M5: central, append-only, tamper-evident audit (AppAuditEvent)
-- Table script (apply once). SQL Server 2014 (compatibility level 120). Idempotent: safe to re-run.
-- Binding design: docs/ENTERPRISE_MODULES_DESIGN.md §2.
--
-- Hash chain (same construction as AppAuditLog, 0009):
--   RowHash(n) = SHA256( PrevHash(n) || SHA256(fields) || SHA256*(OldValueJson) || SHA256*(NewValueJson) || SHA256*(AdditionalMetadata) )
--   PrevHash(n) = RowHash(n-1); first row: 32 zero bytes. SHA256* = dbo.ufn_Sha256_Long (3984-char chunks; 2014-safe).
-- Writers are serialised by an UPDLOCK on the single head row dbo.AppAuditEventHead (LastAuditEventID, LastRowHash);
-- the head also detects tail truncation (usp_AppAuditEvent_Verify → HeadMatches).
-- Inserted ONLY through dbo.usp_AppAuditEvent_Insert (duplicate EventUUID → existing id, Duplicate = 1).
-- UPDATE is always blocked; DELETE is only accepted for rows that are already copied (same RowHash) into
-- archive.AppAuditEventArchive AND older than 365 days — i.e. only the retention procedure
-- dbo.usp_Retention_ArchiveAuditEvents (this script) can remove rows, and every archived range is written to
-- dbo.AppAuditArchiveCheckpoint. DENY INSERT/UPDATE/DELETE for all app roles in 0026.
-- Never stored here: passwords, tokens, PINs, biometrics, salary slip contents, medical documents, DOB/DOJ/card number
-- (AuditRedactor in Infrastructure removes them before calling the procedure).
-- Error numbers 50220-50239 (audit), 50620-50629 (retention).
-- =====================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.AppAuditEvent', N'U') IS NULL
CREATE TABLE dbo.AppAuditEvent
(
    AuditEventID           BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppAuditEvent PRIMARY KEY,
    EventUUID              UNIQUEIDENTIFIER NOT NULL,
    EmployeeID             INT              NULL,       -- no FK: audit must survive any master-data change
    EmployeeCode           NVARCHAR(30)     NULL,
    DeviceID               UNIQUEIDENTIFIER NULL,
    SessionID              UNIQUEIDENTIFIER NULL,
    ModuleName             VARCHAR(30)      NOT NULL,
    ActionName             VARCHAR(60)      NOT NULL,
    EntityType             VARCHAR(50)      NULL,
    EntityID               NVARCHAR(100)    NULL,
    EventCategory          VARCHAR(20)      NOT NULL,   -- Business|Security|Admin|Device|Access
    EventSeverity          TINYINT          NOT NULL,   -- 1 Info 2 Warning 3 High 4 Critical
    EventResult            VARCHAR(10)      NOT NULL,   -- Success|Failure|Denied
    OldValueJson           NVARCHAR(MAX)    NULL,
    NewValueJson           NVARCHAR(MAX)    NULL,
    DeviceEventTimeUtc     DATETIME2(3)     NULL,
    ServerReceivedTimeUtc  DATETIME2(3)     NOT NULL CONSTRAINT DF_AppAuditEvent_ServerReceivedTimeUtc DEFAULT (SYSUTCDATETIME()),
    IPAddress              VARCHAR(45)      NULL,
    ApplicationVersion     VARCHAR(30)      NULL,
    OperatingSystemVersion VARCHAR(50)      NULL,
    OfflineEventFlag       BIT              NOT NULL CONSTRAINT DF_AppAuditEvent_OfflineEventFlag DEFAULT (0),
    GpsLatitude            DECIMAL(9,6)     NULL,
    GpsLongitude           DECIMAL(9,6)     NULL,
    GpsAccuracy            DECIMAL(9,2)     NULL,
    AdditionalMetadata     NVARCHAR(MAX)    NULL,
    CorrelationID          VARCHAR(100)     NULL,
    PrevHash               BINARY(32)       NOT NULL,
    RowHash                BINARY(32)       NOT NULL,
    CONSTRAINT UX_AppAuditEvent_EventUUID UNIQUE (EventUUID),
    CONSTRAINT CK_AppAuditEvent_EventCategory CHECK (EventCategory IN ('Business', 'Security', 'Admin', 'Device', 'Access')),
    CONSTRAINT CK_AppAuditEvent_EventSeverity CHECK (EventSeverity BETWEEN 1 AND 4),
    CONSTRAINT CK_AppAuditEvent_EventResult CHECK (EventResult IN ('Success', 'Failure', 'Denied')),
    CONSTRAINT CK_AppAuditEvent_GpsLatitude CHECK (GpsLatitude IS NULL OR GpsLatitude BETWEEN -90 AND 90),
    CONSTRAINT CK_AppAuditEvent_GpsLongitude CHECK (GpsLongitude IS NULL OR GpsLongitude BETWEEN -180 AND 180),
    CONSTRAINT CK_AppAuditEvent_GpsAccuracy CHECK (GpsAccuracy IS NULL OR GpsAccuracy >= 0)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppAuditEvent_ServerReceivedTimeUtc' AND object_id = OBJECT_ID(N'dbo.AppAuditEvent'))
    CREATE NONCLUSTERED INDEX IX_AppAuditEvent_ServerReceivedTimeUtc ON dbo.AppAuditEvent (ServerReceivedTimeUtc)
        INCLUDE (EmployeeID, ModuleName, ActionName, EventCategory, EventSeverity, EventResult);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppAuditEvent_EmployeeID_ServerReceivedTimeUtc' AND object_id = OBJECT_ID(N'dbo.AppAuditEvent'))
    CREATE NONCLUSTERED INDEX IX_AppAuditEvent_EmployeeID_ServerReceivedTimeUtc ON dbo.AppAuditEvent (EmployeeID, ServerReceivedTimeUtc)
        INCLUDE (ModuleName, ActionName, EventCategory, EventSeverity, EventResult, DeviceID) WHERE EmployeeID IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppAuditEvent_ModuleName_ActionName_ServerReceivedTimeUtc' AND object_id = OBJECT_ID(N'dbo.AppAuditEvent'))
    CREATE NONCLUSTERED INDEX IX_AppAuditEvent_ModuleName_ActionName_ServerReceivedTimeUtc ON dbo.AppAuditEvent (ModuleName, ActionName, ServerReceivedTimeUtc)
        INCLUDE (EmployeeID, EventResult, EventSeverity);
GO

-- Single head row: chain lock + last hash (survives retention; detects tail truncation).
IF OBJECT_ID(N'dbo.AppAuditEventHead', N'U') IS NULL
CREATE TABLE dbo.AppAuditEventHead
(
    HeadID           TINYINT      NOT NULL CONSTRAINT PK_AppAuditEventHead PRIMARY KEY CONSTRAINT DF_AppAuditEventHead_HeadID DEFAULT (1),
    LastAuditEventID BIGINT       NULL,
    LastRowHash      BINARY(32)   NOT NULL,
    RowsWritten      BIGINT       NOT NULL CONSTRAINT DF_AppAuditEventHead_RowsWritten DEFAULT (0),
    UpdatedUtc       DATETIME2(3) NOT NULL CONSTRAINT DF_AppAuditEventHead_UpdatedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_AppAuditEventHead_SingleRow CHECK (HeadID = 1)
);
GO
IF NOT EXISTS (SELECT 1 FROM dbo.AppAuditEventHead)
    INSERT dbo.AppAuditEventHead (HeadID, LastAuditEventID, LastRowHash, RowsWritten)
    VALUES (1, NULL, 0x0000000000000000000000000000000000000000000000000000000000000000, 0);
GO

-- Archive (same columns + ArchivedUtc). Rows arrive by INSERT ... SELECT from the retention procedure only.
IF SCHEMA_ID(N'archive') IS NULL EXEC (N'CREATE SCHEMA archive AUTHORIZATION dbo;');
GO
IF OBJECT_ID(N'archive.AppAuditEventArchive', N'U') IS NULL
CREATE TABLE archive.AppAuditEventArchive
(
    AuditEventID           BIGINT           NOT NULL CONSTRAINT PK_AppAuditEventArchive PRIMARY KEY CLUSTERED,
    EventUUID              UNIQUEIDENTIFIER NOT NULL,
    EmployeeID             INT              NULL,
    EmployeeCode           NVARCHAR(30)     NULL,
    DeviceID               UNIQUEIDENTIFIER NULL,
    SessionID              UNIQUEIDENTIFIER NULL,
    ModuleName             VARCHAR(30)      NOT NULL,
    ActionName             VARCHAR(60)      NOT NULL,
    EntityType             VARCHAR(50)      NULL,
    EntityID               NVARCHAR(100)    NULL,
    EventCategory          VARCHAR(20)      NOT NULL,
    EventSeverity          TINYINT          NOT NULL,
    EventResult            VARCHAR(10)      NOT NULL,
    OldValueJson           NVARCHAR(MAX)    NULL,
    NewValueJson           NVARCHAR(MAX)    NULL,
    DeviceEventTimeUtc     DATETIME2(3)     NULL,
    ServerReceivedTimeUtc  DATETIME2(3)     NOT NULL,
    IPAddress              VARCHAR(45)      NULL,
    ApplicationVersion     VARCHAR(30)      NULL,
    OperatingSystemVersion VARCHAR(50)      NULL,
    OfflineEventFlag       BIT              NOT NULL,
    GpsLatitude            DECIMAL(9,6)     NULL,
    GpsLongitude           DECIMAL(9,6)     NULL,
    GpsAccuracy            DECIMAL(9,2)     NULL,
    AdditionalMetadata     NVARCHAR(MAX)    NULL,
    CorrelationID          VARCHAR(100)     NULL,
    PrevHash               BINARY(32)       NOT NULL,
    RowHash                BINARY(32)       NOT NULL,
    ArchivedUtc            DATETIME2(3)     NOT NULL CONSTRAINT DF_AppAuditEventArchive_ArchivedUtc DEFAULT (SYSUTCDATETIME())
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppAuditEventArchive_EventUUID' AND object_id = OBJECT_ID(N'archive.AppAuditEventArchive'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_AppAuditEventArchive_EventUUID ON archive.AppAuditEventArchive (EventUUID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppAuditEventArchive_EmployeeID_ServerReceivedTimeUtc' AND object_id = OBJECT_ID(N'archive.AppAuditEventArchive'))
    CREATE NONCLUSTERED INDEX IX_AppAuditEventArchive_EmployeeID_ServerReceivedTimeUtc ON archive.AppAuditEventArchive (EmployeeID, ServerReceivedTimeUtc) WHERE EmployeeID IS NOT NULL;
GO

-- One row per archived range (chain anchor of the archived part).
IF OBJECT_ID(N'dbo.AppAuditArchiveCheckpoint', N'U') IS NULL
CREATE TABLE dbo.AppAuditArchiveCheckpoint
(
    CheckpointID      BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppAuditArchiveCheckpoint PRIMARY KEY,
    RetentionRunID    BIGINT       NULL,
    FromAuditEventID  BIGINT       NOT NULL,
    ToAuditEventID    BIGINT       NOT NULL,
    RowsArchived      INT          NOT NULL,
    FirstPrevHash     BINARY(32)   NOT NULL,   -- PrevHash of the first archived row
    LastRowHash       BINARY(32)   NOT NULL,   -- chain head of the archived range (= PrevHash of the next live row)
    MaxServerReceivedUtc DATETIME2(3) NOT NULL,
    CutoffUtc         DATETIME2(3) NOT NULL,
    CreatedUtc        DATETIME2(3) NOT NULL CONSTRAINT DF_AppAuditArchiveCheckpoint_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_AppAuditArchiveCheckpoint_Range CHECK (FromAuditEventID <= ToAuditEventID AND RowsArchived > 0)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppAuditArchiveCheckpoint_ToAuditEventID' AND object_id = OBJECT_ID(N'dbo.AppAuditArchiveCheckpoint'))
    CREATE NONCLUSTERED INDEX IX_AppAuditArchiveCheckpoint_ToAuditEventID ON dbo.AppAuditArchiveCheckpoint (ToAuditEventID) INCLUDE (LastRowHash);
GO

-- =====================================================================================================
-- Triggers
-- =====================================================================================================
IF OBJECT_ID(N'dbo.TR_AppAuditEvent_BlockUpdate', N'TR') IS NOT NULL DROP TRIGGER dbo.TR_AppAuditEvent_BlockUpdate;
GO
CREATE TRIGGER dbo.TR_AppAuditEvent_BlockUpdate ON dbo.AppAuditEvent
INSTEAD OF UPDATE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50230, N'AppAuditEvent is append-only: UPDATE is not permitted (tamper-evident hash chain).', 1;
END;
GO

IF OBJECT_ID(N'dbo.TR_AppAuditEvent_GuardDelete', N'TR') IS NOT NULL DROP TRIGGER dbo.TR_AppAuditEvent_GuardDelete;
GO
-- DELETE is only accepted for rows that already exist in the archive with the same RowHash and are older than 365 days.
CREATE TRIGGER dbo.TR_AppAuditEvent_GuardDelete ON dbo.AppAuditEvent
AFTER DELETE
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1
               FROM deleted AS d
               WHERE d.ServerReceivedTimeUtc >= DATEADD(DAY, -365, SYSUTCDATETIME())
                  OR NOT EXISTS (SELECT 1 FROM archive.AppAuditEventArchive AS a
                                 WHERE a.AuditEventID = d.AuditEventID AND a.RowHash = d.RowHash))
        THROW 50231, N'AppAuditEvent is append-only: rows can only be removed by the retention procedure after archiving (>= 365 days).', 1;
END;
GO

IF OBJECT_ID(N'archive.TR_AppAuditEventArchive_BlockModify', N'TR') IS NOT NULL DROP TRIGGER archive.TR_AppAuditEventArchive_BlockModify;
GO
CREATE TRIGGER archive.TR_AppAuditEventArchive_BlockModify ON archive.AppAuditEventArchive
INSTEAD OF UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50232, N'archive.AppAuditEventArchive is append-only: UPDATE and DELETE are not permitted.', 1;
END;
GO

IF OBJECT_ID(N'dbo.TR_AppAuditArchiveCheckpoint_BlockModify', N'TR') IS NOT NULL DROP TRIGGER dbo.TR_AppAuditArchiveCheckpoint_BlockModify;
GO
CREATE TRIGGER dbo.TR_AppAuditArchiveCheckpoint_BlockModify ON dbo.AppAuditArchiveCheckpoint
INSTEAD OF UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50233, N'AppAuditArchiveCheckpoint is append-only: UPDATE and DELETE are not permitted.', 1;
END;
GO

IF OBJECT_ID(N'dbo.TR_AppAuditEventHead_BlockDelete', N'TR') IS NOT NULL DROP TRIGGER dbo.TR_AppAuditEventHead_BlockDelete;
GO
CREATE TRIGGER dbo.TR_AppAuditEventHead_BlockDelete ON dbo.AppAuditEventHead
INSTEAD OF DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50234, N'AppAuditEventHead cannot be deleted.', 1;
END;
GO

-- =====================================================================================================
-- Hash function and procedures
-- =====================================================================================================
IF OBJECT_ID(N'dbo.ufn_AppAuditEvent_ComputeHash', N'FN') IS NOT NULL DROP FUNCTION dbo.ufn_AppAuditEvent_ComputeHash;
GO
CREATE FUNCTION dbo.ufn_AppAuditEvent_ComputeHash
(
    @PrevHash               BINARY(32),
    @EventUUID              UNIQUEIDENTIFIER,
    @EmployeeID             INT,
    @EmployeeCode           NVARCHAR(30),
    @DeviceID               UNIQUEIDENTIFIER,
    @SessionID              UNIQUEIDENTIFIER,
    @ModuleName             VARCHAR(30),
    @ActionName             VARCHAR(60),
    @EntityType             VARCHAR(50),
    @EntityID               NVARCHAR(100),
    @EventCategory          VARCHAR(20),
    @EventSeverity          TINYINT,
    @EventResult            VARCHAR(10),
    @OldValueJson           NVARCHAR(MAX),
    @NewValueJson           NVARCHAR(MAX),
    @DeviceEventTimeUtc     DATETIME2(3),
    @ServerReceivedTimeUtc  DATETIME2(3),
    @IPAddress              VARCHAR(45),
    @ApplicationVersion     VARCHAR(30),
    @OperatingSystemVersion VARCHAR(50),
    @OfflineEventFlag       BIT,
    @GpsLatitude            DECIMAL(9,6),
    @GpsLongitude           DECIMAL(9,6),
    @GpsAccuracy            DECIMAL(9,2),
    @AdditionalMetadata     NVARCHAR(MAX),
    @CorrelationID          VARCHAR(100)
)
RETURNS BINARY(32)
AS
BEGIN
    DECLARE @Sep NCHAR(1) = NCHAR(31), @Null NCHAR(1) = NCHAR(30);
    -- Bounded (< 900 chars = < 1800 bytes) so a single HASHBYTES call is safe on SQL Server 2014.
    DECLARE @Fields NVARCHAR(1200) =
          CONVERT(NVARCHAR(36), @EventUUID)                                    + @Sep
        + ISNULL(CONVERT(NVARCHAR(11), @EmployeeID), @Null)                    + @Sep
        + ISNULL(@EmployeeCode, @Null)                                         + @Sep
        + ISNULL(CONVERT(NVARCHAR(36), @DeviceID), @Null)                      + @Sep
        + ISNULL(CONVERT(NVARCHAR(36), @SessionID), @Null)                     + @Sep
        + ISNULL(CAST(@ModuleName AS NVARCHAR(30)), @Null)                     + @Sep
        + ISNULL(CAST(@ActionName AS NVARCHAR(60)), @Null)                     + @Sep
        + ISNULL(CAST(@EntityType AS NVARCHAR(50)), @Null)                     + @Sep
        + ISNULL(@EntityID, @Null)                                             + @Sep
        + ISNULL(CAST(@EventCategory AS NVARCHAR(20)), @Null)                  + @Sep
        + ISNULL(CONVERT(NVARCHAR(3), @EventSeverity), @Null)                  + @Sep
        + ISNULL(CAST(@EventResult AS NVARCHAR(10)), @Null)                    + @Sep
        + ISNULL(CONVERT(NVARCHAR(30), @DeviceEventTimeUtc, 126), @Null)       + @Sep
        + ISNULL(CONVERT(NVARCHAR(30), @ServerReceivedTimeUtc, 126), @Null)    + @Sep
        + ISNULL(CAST(@IPAddress AS NVARCHAR(45)), @Null)                      + @Sep
        + ISNULL(CAST(@ApplicationVersion AS NVARCHAR(30)), @Null)             + @Sep
        + ISNULL(CAST(@OperatingSystemVersion AS NVARCHAR(50)), @Null)         + @Sep
        + ISNULL(CONVERT(NVARCHAR(1), @OfflineEventFlag), @Null)               + @Sep
        + ISNULL(CONVERT(NVARCHAR(20), @GpsLatitude), @Null)                   + @Sep
        + ISNULL(CONVERT(NVARCHAR(20), @GpsLongitude), @Null)                  + @Sep
        + ISNULL(CONVERT(NVARCHAR(20), @GpsAccuracy), @Null)                   + @Sep
        + ISNULL(CAST(@CorrelationID AS NVARCHAR(100)), @Null);

    RETURN HASHBYTES('SHA2_256',
              @PrevHash
            + HASHBYTES('SHA2_256', @Fields)
            + dbo.ufn_Sha256_Long(@OldValueJson)
            + dbo.ufn_Sha256_Long(@NewValueJson)
            + dbo.ufn_Sha256_Long(@AdditionalMetadata));
END;
GO

IF OBJECT_ID(N'dbo.usp_AppAuditEvent_Insert', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_AppAuditEvent_Insert;
GO
/* Appends one event to the AppAuditEvent hash chain (idempotent on @EventUUID; NULL = server generates one).
   May be called inside a caller transaction (audit-or-fail); the head-row lock is then held until the caller commits.
   Result set (1 row): AuditEventID BIGINT, EventUUID UNIQUEIDENTIFIER, Duplicate BIT (1 = EventUUID already stored;
   the existing row is returned and nothing is written), RowHash BINARY(32), ServerReceivedTimeUtc DATETIME2(3) */
CREATE PROCEDURE dbo.usp_AppAuditEvent_Insert
    @EventUUID              UNIQUEIDENTIFIER = NULL,
    @EmployeeID             INT              = NULL,
    @EmployeeCode           NVARCHAR(30)     = NULL,
    @DeviceID               UNIQUEIDENTIFIER = NULL,
    @SessionID              UNIQUEIDENTIFIER = NULL,
    @ModuleName             VARCHAR(30),
    @ActionName             VARCHAR(60),
    @EntityType             VARCHAR(50)      = NULL,
    @EntityID               NVARCHAR(100)    = NULL,
    @EventCategory          VARCHAR(20)      = 'Business',
    @EventSeverity          TINYINT          = 1,
    @EventResult            VARCHAR(10)      = 'Success',
    @OldValueJson           NVARCHAR(MAX)    = NULL,
    @NewValueJson           NVARCHAR(MAX)    = NULL,
    @DeviceEventTimeUtc     DATETIME2(3)     = NULL,
    @IPAddress              VARCHAR(45)      = NULL,
    @ApplicationVersion     VARCHAR(30)      = NULL,
    @OperatingSystemVersion VARCHAR(50)      = NULL,
    @OfflineEventFlag       BIT              = 0,
    @GpsLatitude            DECIMAL(9,6)     = NULL,
    @GpsLongitude           DECIMAL(9,6)     = NULL,
    @GpsAccuracy            DECIMAL(9,2)     = NULL,
    @AdditionalMetadata     NVARCHAR(MAX)    = NULL,
    @CorrelationID          VARCHAR(100)     = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @ModuleName IS NULL OR @ActionName IS NULL
        THROW 50220, N'usp_AppAuditEvent_Insert: @ModuleName and @ActionName are required.', 1;
    IF @EventCategory IS NULL OR @EventCategory NOT IN ('Business', 'Security', 'Admin', 'Device', 'Access')
        THROW 50221, N'usp_AppAuditEvent_Insert: @EventCategory must be Business, Security, Admin, Device or Access.', 1;
    IF @EventSeverity IS NULL OR @EventSeverity NOT BETWEEN 1 AND 4
        THROW 50222, N'usp_AppAuditEvent_Insert: @EventSeverity must be 1-4.', 1;
    IF @EventResult IS NULL OR @EventResult NOT IN ('Success', 'Failure', 'Denied')
        THROW 50223, N'usp_AppAuditEvent_Insert: @EventResult must be Success, Failure or Denied.', 1;
    IF (@GpsLatitude IS NOT NULL AND @GpsLatitude NOT BETWEEN -90 AND 90) OR (@GpsLongitude IS NOT NULL AND @GpsLongitude NOT BETWEEN -180 AND 180)
        THROW 50224, N'usp_AppAuditEvent_Insert: GPS coordinates out of range.', 1;

    SET @EventUUID = ISNULL(@EventUUID, NEWID());
    SET @OfflineEventFlag = ISNULL(@OfflineEventFlag, 0);

    DECLARE @OwnTran BIT = CASE WHEN @@TRANCOUNT = 0 THEN 1 ELSE 0 END;
    DECLARE @Now DATETIME2(3), @Prev BINARY(32), @HeadID BIGINT, @RowHash BINARY(32), @ID BIGINT;

    BEGIN TRY
        IF @OwnTran = 1 BEGIN TRANSACTION;

        -- Chain lock: the single head row (UPDLOCK held until commit).
        SELECT @Prev = h.LastRowHash, @HeadID = h.LastAuditEventID
        FROM dbo.AppAuditEventHead AS h WITH (UPDLOCK, HOLDLOCK)
        WHERE h.HeadID = 1;
        IF @Prev IS NULL THROW 50225, N'usp_AppAuditEvent_Insert: AppAuditEventHead row is missing.', 1;

        -- Idempotency (under the chain lock, so two concurrent uploads of the same event cannot both insert).
        SELECT @ID = a.AuditEventID, @RowHash = a.RowHash, @Now = a.ServerReceivedTimeUtc
        FROM dbo.AppAuditEvent AS a WHERE a.EventUUID = @EventUUID;
        IF @ID IS NULL
            SELECT @ID = a.AuditEventID, @RowHash = a.RowHash, @Now = a.ServerReceivedTimeUtc
            FROM archive.AppAuditEventArchive AS a WHERE a.EventUUID = @EventUUID;

        IF @ID IS NOT NULL
        BEGIN
            IF @OwnTran = 1 COMMIT TRANSACTION;
            SELECT @ID AS AuditEventID, @EventUUID AS EventUUID, CAST(1 AS BIT) AS Duplicate, @RowHash AS RowHash, @Now AS ServerReceivedTimeUtc;
            RETURN;
        END

        SET @Now = SYSUTCDATETIME();   -- taken under the lock → ServerReceivedTimeUtc is monotonic with AuditEventID
        SET @RowHash = dbo.ufn_AppAuditEvent_ComputeHash(@Prev, @EventUUID, @EmployeeID, @EmployeeCode, @DeviceID, @SessionID,
                           @ModuleName, @ActionName, @EntityType, @EntityID, @EventCategory, @EventSeverity, @EventResult,
                           @OldValueJson, @NewValueJson, @DeviceEventTimeUtc, @Now, @IPAddress, @ApplicationVersion,
                           @OperatingSystemVersion, @OfflineEventFlag, @GpsLatitude, @GpsLongitude, @GpsAccuracy,
                           @AdditionalMetadata, @CorrelationID);

        INSERT dbo.AppAuditEvent (EventUUID, EmployeeID, EmployeeCode, DeviceID, SessionID, ModuleName, ActionName, EntityType, EntityID,
                                  EventCategory, EventSeverity, EventResult, OldValueJson, NewValueJson, DeviceEventTimeUtc,
                                  ServerReceivedTimeUtc, IPAddress, ApplicationVersion, OperatingSystemVersion, OfflineEventFlag,
                                  GpsLatitude, GpsLongitude, GpsAccuracy, AdditionalMetadata, CorrelationID, PrevHash, RowHash)
        VALUES (@EventUUID, @EmployeeID, @EmployeeCode, @DeviceID, @SessionID, @ModuleName, @ActionName, @EntityType, @EntityID,
                @EventCategory, @EventSeverity, @EventResult, @OldValueJson, @NewValueJson, @DeviceEventTimeUtc,
                @Now, @IPAddress, @ApplicationVersion, @OperatingSystemVersion, @OfflineEventFlag,
                @GpsLatitude, @GpsLongitude, @GpsAccuracy, @AdditionalMetadata, @CorrelationID, @Prev, @RowHash);
        SET @ID = SCOPE_IDENTITY();

        UPDATE dbo.AppAuditEventHead
           SET LastAuditEventID = @ID, LastRowHash = @RowHash, RowsWritten = RowsWritten + 1, UpdatedUtc = @Now
         WHERE HeadID = 1;

        IF @OwnTran = 1 COMMIT TRANSACTION;
        SELECT @ID AS AuditEventID, @EventUUID AS EventUUID, CAST(0 AS BIT) AS Duplicate, @RowHash AS RowHash, @Now AS ServerReceivedTimeUtc;
    END TRY
    BEGIN CATCH
        IF @OwnTran = 1 AND XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END;
GO

IF OBJECT_ID(N'dbo.usp_AppAuditEvent_Verify', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_AppAuditEvent_Verify;
GO
/* Recomputes the chain of the LIVE table between @FromID and @ToID (NULL = first / last live row).
   The expected PrevHash of the first checked row comes from the previous live row, else the archive, else the newest
   archive checkpoint, else 32 zero bytes.
   Result set (always 1 row): IsValid BIT, RowsChecked BIGINT, FirstBrokenAuditEventID BIGINT NULL,
   Problem VARCHAR(30) NULL ('PrevHashMismatch' = row deleted/inserted/reordered before it, 'RowHashMismatch' = row modified,
   'HeadMismatch' = rows after the last live row were removed or the head was altered),
   FromAuditEventID, ToAuditEventID, HeadAuditEventID BIGINT NULL, HeadRowHash BINARY(32), HeadMatches BIT */
CREATE PROCEDURE dbo.usp_AppAuditEvent_Verify
    @FromID BIGINT = NULL,
    @ToID   BIGINT = NULL
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Genesis BINARY(32) = 0x0000000000000000000000000000000000000000000000000000000000000000;
    DECLARE @ExpectedFirstPrev BINARY(32), @Rows BIGINT, @BrokenID BIGINT, @Problem VARCHAR(30);
    DECLARE @HeadID BIGINT, @HeadHash BINARY(32), @LastLiveID BIGINT, @LastLiveHash BINARY(32), @HeadMatches BIT;

    IF @FromID IS NULL SELECT @FromID = MIN(AuditEventID) FROM dbo.AppAuditEvent;
    IF @ToID   IS NULL SELECT @ToID   = MAX(AuditEventID) FROM dbo.AppAuditEvent;

    SELECT TOP (1) @ExpectedFirstPrev = RowHash FROM dbo.AppAuditEvent WHERE AuditEventID < @FromID ORDER BY AuditEventID DESC;
    IF @ExpectedFirstPrev IS NULL
        SELECT TOP (1) @ExpectedFirstPrev = RowHash FROM archive.AppAuditEventArchive WHERE AuditEventID < @FromID ORDER BY AuditEventID DESC;
    IF @ExpectedFirstPrev IS NULL
        SELECT TOP (1) @ExpectedFirstPrev = LastRowHash FROM dbo.AppAuditArchiveCheckpoint WHERE ToAuditEventID < @FromID ORDER BY ToAuditEventID DESC;
    SET @ExpectedFirstPrev = ISNULL(@ExpectedFirstPrev, @Genesis);

    ;WITH r AS
    (
        SELECT a.AuditEventID, a.PrevHash, a.RowHash,
               LAG(a.RowHash, 1, @ExpectedFirstPrev) OVER (ORDER BY a.AuditEventID) AS ExpectedPrev,
               dbo.ufn_AppAuditEvent_ComputeHash(a.PrevHash, a.EventUUID, a.EmployeeID, a.EmployeeCode, a.DeviceID, a.SessionID,
                   a.ModuleName, a.ActionName, a.EntityType, a.EntityID, a.EventCategory, a.EventSeverity, a.EventResult,
                   a.OldValueJson, a.NewValueJson, a.DeviceEventTimeUtc, a.ServerReceivedTimeUtc, a.IPAddress, a.ApplicationVersion,
                   a.OperatingSystemVersion, a.OfflineEventFlag, a.GpsLatitude, a.GpsLongitude, a.GpsAccuracy,
                   a.AdditionalMetadata, a.CorrelationID) AS Recomputed
        FROM dbo.AppAuditEvent AS a
        WHERE a.AuditEventID BETWEEN @FromID AND @ToID
    )
    SELECT TOP (1) @BrokenID = r.AuditEventID,
                   @Problem  = CASE WHEN r.PrevHash <> r.ExpectedPrev THEN 'PrevHashMismatch' ELSE 'RowHashMismatch' END
    FROM r
    WHERE r.PrevHash <> r.ExpectedPrev OR r.RowHash <> r.Recomputed
    ORDER BY r.AuditEventID;

    SELECT @Rows = COUNT_BIG(*) FROM dbo.AppAuditEvent WHERE AuditEventID BETWEEN @FromID AND @ToID;

    SELECT @HeadID = LastAuditEventID, @HeadHash = LastRowHash FROM dbo.AppAuditEventHead WHERE HeadID = 1;
    SELECT TOP (1) @LastLiveID = AuditEventID, @LastLiveHash = RowHash FROM dbo.AppAuditEvent ORDER BY AuditEventID DESC;
    IF @LastLiveID IS NULL   -- everything archived (or nothing written yet)
        SELECT TOP (1) @LastLiveID = AuditEventID, @LastLiveHash = RowHash FROM archive.AppAuditEventArchive ORDER BY AuditEventID DESC;
    SET @HeadMatches = CASE WHEN (@HeadID IS NULL AND @LastLiveID IS NULL)
                              OR (@HeadID = @LastLiveID AND @HeadHash = @LastLiveHash) THEN 1 ELSE 0 END;
    IF @BrokenID IS NULL AND @HeadMatches = 0 SET @Problem = 'HeadMismatch';

    SELECT CAST(CASE WHEN @BrokenID IS NULL AND @HeadMatches = 1 THEN 1 ELSE 0 END AS BIT) AS IsValid,
           ISNULL(@Rows, 0) AS RowsChecked, @BrokenID AS FirstBrokenAuditEventID, @Problem AS Problem,
           @FromID AS FromAuditEventID, @ToID AS ToAuditEventID, @HeadID AS HeadAuditEventID, @HeadHash AS HeadRowHash,
           @HeadMatches AS HeadMatches;
END;
GO

IF OBJECT_ID(N'dbo.usp_AppAuditEvent_GetHead', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_AppAuditEvent_GetHead;
GO
/* Chain head for external anchoring. Result set (1 row): AuditEventID BIGINT NULL, UpdatedUtc DATETIME2(3), RowHashHex CHAR(64), RowsWritten BIGINT */
CREATE PROCEDURE dbo.usp_AppAuditEvent_GetHead
AS
BEGIN
    SET NOCOUNT ON;
    SELECT LastAuditEventID AS AuditEventID, UpdatedUtc, LOWER(CONVERT(CHAR(64), LastRowHash, 2)) AS RowHashHex, RowsWritten
    FROM dbo.AppAuditEventHead WHERE HeadID = 1;
END;
GO

-- =====================================================================================================
-- Retention: archive AppAuditEvent (never purged by the system)
-- =====================================================================================================
IF OBJECT_ID(N'dbo.usp_Retention_ArchiveAuditEvents', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Retention_ArchiveAuditEvents;
GO
/* Moves the contiguous chain prefix of AppAuditEvent with ServerReceivedTimeUtc < @CutoffUtc into archive.AppAuditEventArchive,
   @BatchSize rows per transaction, and writes one AppAuditArchiveCheckpoint row per batch.
   @CutoffUtc NULL = now - AuditRetentionDays (setting, default 730; never below 365). A cutoff newer than that is refused.
   Only a contiguous prefix (by AuditEventID) is archived, so the live chain always starts right after the last checkpoint.
   Must not run inside a caller transaction. Result set (1 row): RetentionRunID, RowsMoved BIGINT, Batches INT, CutoffUtc */
CREATE PROCEDURE dbo.usp_Retention_ArchiveAuditEvents
    @CutoffUtc  DATETIME2(3) = NULL,
    @BatchSize  INT          = 5000,
    @MaxBatches INT          = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF @@TRANCOUNT > 0 THROW 50600, N'Retention procedures must not run inside a transaction.', 1;
    IF @BatchSize IS NULL OR @BatchSize NOT BETWEEN 100 AND 100000 THROW 50601, N'@BatchSize must be between 100 and 100000.', 1;

    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @Days INT = dbo.ufn_AppSettings_GetInt('AuditRetentionDays', NULL, 730);
    IF @Days < 365 SET @Days = 365;
    DECLARE @Limit DATETIME2(3) = DATEADD(DAY, -@Days, @Now);
    DECLARE @RunID BIGINT, @Rows INT, @Total BIGINT = 0, @Batches INT = 0, @Msg NVARCHAR(2000);
    DECLARE @MaxID BIGINT, @FirstNewer BIGINT, @FromID BIGINT, @ToID BIGINT, @FirstPrev BINARY(32), @LastHash BINARY(32), @MaxRecv DATETIME2(3);
    SET @CutoffUtc = ISNULL(@CutoffUtc, @Limit);

    INSERT dbo.AppRetentionRun (JobName, CutoffUtc, BatchSize) VALUES ('ArchiveAuditEvents', @CutoffUtc, @BatchSize);
    SET @RunID = SCOPE_IDENTITY();

    IF @CutoffUtc > @Limit
    BEGIN
        SET @Msg = N'Refused: cutoff is newer than AuditRetentionDays (' + CONVERT(NVARCHAR(10), @Days) + N' days, minimum 365).';
        UPDATE dbo.AppRetentionRun SET Status = 'Refused', FinishedUtc = SYSUTCDATETIME(), Message = @Msg WHERE RetentionRunID = @RunID;
        THROW 50620, @Msg, 1;
    END

    -- Contiguous prefix: everything below the first row that is not old enough.
    SELECT @FirstNewer = MIN(AuditEventID) FROM dbo.AppAuditEvent WHERE ServerReceivedTimeUtc >= @CutoffUtc;
    SELECT @MaxID = CASE WHEN @FirstNewer IS NULL THEN MAX(AuditEventID) ELSE @FirstNewer - 1 END FROM dbo.AppAuditEvent;

    BEGIN TRY
        WHILE @MaxID IS NOT NULL
        BEGIN
            SELECT @FromID = NULL, @ToID = NULL, @Rows = 0;
            BEGIN TRANSACTION;

            SELECT @FromID = MIN(AuditEventID) FROM dbo.AppAuditEvent WHERE AuditEventID <= @MaxID;
            IF @FromID IS NULL BEGIN COMMIT TRANSACTION; BREAK; END

            SELECT @ToID = MAX(x.AuditEventID), @Rows = COUNT(*), @MaxRecv = MAX(x.ServerReceivedTimeUtc)
            FROM (SELECT TOP (@BatchSize) AuditEventID, ServerReceivedTimeUtc FROM dbo.AppAuditEvent
                  WHERE AuditEventID <= @MaxID ORDER BY AuditEventID) AS x;

            INSERT archive.AppAuditEventArchive (AuditEventID, EventUUID, EmployeeID, EmployeeCode, DeviceID, SessionID, ModuleName, ActionName,
                   EntityType, EntityID, EventCategory, EventSeverity, EventResult, OldValueJson, NewValueJson, DeviceEventTimeUtc,
                   ServerReceivedTimeUtc, IPAddress, ApplicationVersion, OperatingSystemVersion, OfflineEventFlag, GpsLatitude, GpsLongitude,
                   GpsAccuracy, AdditionalMetadata, CorrelationID, PrevHash, RowHash, ArchivedUtc)
            SELECT AuditEventID, EventUUID, EmployeeID, EmployeeCode, DeviceID, SessionID, ModuleName, ActionName,
                   EntityType, EntityID, EventCategory, EventSeverity, EventResult, OldValueJson, NewValueJson, DeviceEventTimeUtc,
                   ServerReceivedTimeUtc, IPAddress, ApplicationVersion, OperatingSystemVersion, OfflineEventFlag, GpsLatitude, GpsLongitude,
                   GpsAccuracy, AdditionalMetadata, CorrelationID, PrevHash, RowHash, @Now
            FROM dbo.AppAuditEvent
            WHERE AuditEventID BETWEEN @FromID AND @ToID;

            SELECT @FirstPrev = PrevHash FROM dbo.AppAuditEvent WHERE AuditEventID = @FromID;
            SELECT @LastHash  = RowHash  FROM dbo.AppAuditEvent WHERE AuditEventID = @ToID;

            DELETE FROM dbo.AppAuditEvent WHERE AuditEventID BETWEEN @FromID AND @ToID;   -- guarded by TR_AppAuditEvent_GuardDelete

            INSERT dbo.AppAuditArchiveCheckpoint (RetentionRunID, FromAuditEventID, ToAuditEventID, RowsArchived, FirstPrevHash, LastRowHash,
                                                  MaxServerReceivedUtc, CutoffUtc)
            VALUES (@RunID, @FromID, @ToID, @Rows, @FirstPrev, @LastHash, @MaxRecv, @CutoffUtc);
            COMMIT TRANSACTION;

            SELECT @Total += @Rows, @Batches += 1;
            UPDATE dbo.AppRetentionRun SET RowsAffected = @Total, BatchesRun = @Batches WHERE RetentionRunID = @RunID;
            IF @Rows < @BatchSize OR (@MaxBatches IS NOT NULL AND @Batches >= @MaxBatches) BREAK;
        END

        UPDATE dbo.AppRetentionRun SET Status = 'Succeeded', FinishedUtc = SYSUTCDATETIME(), RowsAffected = @Total, BatchesRun = @Batches
         WHERE RetentionRunID = @RunID;
        SELECT @RunID AS RetentionRunID, @Total AS RowsMoved, @Batches AS Batches, @CutoffUtc AS CutoffUtc;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        SET @Msg = LEFT(ERROR_MESSAGE(), 2000);
        UPDATE dbo.AppRetentionRun SET Status = 'Failed', FinishedUtc = SYSUTCDATETIME(), Message = @Msg, RowsAffected = @Total, BatchesRun = @Batches
         WHERE RetentionRunID = @RunID;
        THROW;
    END CATCH
END;
GO
