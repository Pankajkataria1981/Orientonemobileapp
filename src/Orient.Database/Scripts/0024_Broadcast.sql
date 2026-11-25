-- =====================================================================================================
-- 0024_Broadcast.sql  —  Enterprise module M4: broadcast categories, broadcasts, resolved recipients, saved
-- recipient groups, delivery attempts, read receipts, acknowledgments, device push token, retention.
-- Table script (apply once). SQL Server 2014 (compatibility level 120). Idempotent: safe to re-run.
-- Binding design: docs/ENTERPRISE_MODULES_DESIGN.md §6.
--   * Priority: 1 Normal 2 Important 3 Emergency.  Status: 1 Scheduled 2 Sending 3 Sent 4 Cancelled 5 Expired.
--   * Delivery Status: 1 Pending 2 AcceptedByProvider 3 Failed 4 DeliveredToApp.
--     "Delivered" ONLY when the app fetched the message (DeliveredToApp); provider acceptance is not delivery, not read.
--   * Spec "AppBroadcastSchedule" ≡ AppBroadcastMaster.ScheduledUtc; "AppBroadcastSettings" ≡ AppSettings Broadcast* keys.
--   * Recipients are resolved server-side at send time (intersected with the sender's scope) — never by the client.
-- Error numbers 50640-50649 (retention).
-- =====================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- ---------------------------------------------------------------- Device push token (FCM)
IF COL_LENGTH(N'dbo.AppDeviceRegistration', N'PushToken') IS NULL
    ALTER TABLE dbo.AppDeviceRegistration ADD PushToken NVARCHAR(512) NULL;
ELSE IF COL_LENGTH(N'dbo.AppDeviceRegistration', N'PushToken') < 1024   -- widen an older/narrower column; never narrow
    ALTER TABLE dbo.AppDeviceRegistration ALTER COLUMN PushToken NVARCHAR(512) NULL;
IF COL_LENGTH(N'dbo.AppDeviceRegistration', N'PushTokenUpdatedUtc') IS NULL
    ALTER TABLE dbo.AppDeviceRegistration ADD PushTokenUpdatedUtc DATETIME2(3) NULL;
GO

-- ---------------------------------------------------------------- Categories
IF OBJECT_ID(N'dbo.AppBroadcastCategory', N'U') IS NULL
CREATE TABLE dbo.AppBroadcastCategory
(
    CategoryID      INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppBroadcastCategory PRIMARY KEY,
    Code            VARCHAR(30)    NOT NULL,
    NameEn          NVARCHAR(100)  NOT NULL,
    NameHi          NVARCHAR(100)  NULL,
    DefaultPriority TINYINT        NOT NULL CONSTRAINT DF_AppBroadcastCategory_DefaultPriority DEFAULT (1),
    IsEmergency     BIT            NOT NULL CONSTRAINT DF_AppBroadcastCategory_IsEmergency DEFAULT (0),
    SortOrder       INT            NOT NULL CONSTRAINT DF_AppBroadcastCategory_SortOrder DEFAULT (0),
    IsActive        BIT            NOT NULL CONSTRAINT DF_AppBroadcastCategory_IsActive DEFAULT (1),
    CreatedUtc      DATETIME2(3)   NOT NULL CONSTRAINT DF_AppBroadcastCategory_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedUtc      DATETIME2(3)   NULL,
    CONSTRAINT UX_AppBroadcastCategory_Code UNIQUE (Code),
    CONSTRAINT CK_AppBroadcastCategory_DefaultPriority CHECK (DefaultPriority BETWEEN 1 AND 3)
);
GO

-- ---------------------------------------------------------------- Broadcasts (client GUID ⇒ idempotent mobile create)
IF OBJECT_ID(N'dbo.AppBroadcastMaster', N'U') IS NULL
CREATE TABLE dbo.AppBroadcastMaster
(
    BroadcastID           UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_AppBroadcastMaster PRIMARY KEY NONCLUSTERED,
    RowNo                 BIGINT IDENTITY(1,1) NOT NULL,
    SenderEmployeeID      INT              NOT NULL CONSTRAINT FK_AppBroadcastMaster_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    Title                 NVARCHAR(200)    NOT NULL,
    Body                  NVARCHAR(4000)   NOT NULL,
    CategoryID            INT              NOT NULL CONSTRAINT FK_AppBroadcastMaster_AppBroadcastCategory REFERENCES dbo.AppBroadcastCategory (CategoryID),
    Priority              TINYINT          NOT NULL CONSTRAINT DF_AppBroadcastMaster_Priority DEFAULT (1),
    RequireAck            BIT              NOT NULL CONSTRAINT DF_AppBroadcastMaster_RequireAck DEFAULT (0),
    ScheduledUtc          DATETIME2(3)     NULL,     -- NULL = send now
    ExpiresUtc            DATETIME2(3)     NULL,
    Status                TINYINT          NOT NULL CONSTRAINT DF_AppBroadcastMaster_Status DEFAULT (1),
    TargetJson            NVARCHAR(MAX)    NOT NULL, -- what the sender chose (opaque to SQL)
    ResolvedRecipientCount INT             NULL,
    AttachmentPath        NVARCHAR(400)    NULL,     -- relative evidence-store path
    AttachmentSha256      CHAR(64)         NULL,
    AttachmentContentType VARCHAR(100)     NULL,
    DeviceID              UNIQUEIDENTIFIER NULL,     -- when created from the mobile app
    CreatedUtc            DATETIME2(3)     NOT NULL CONSTRAINT DF_AppBroadcastMaster_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    SentUtc               DATETIME2(3)     NULL,
    CancelledUtc          DATETIME2(3)     NULL,
    DeletedUtc            DATETIME2(3)     NULL,
    DeletedBy             INT              NULL CONSTRAINT FK_AppBroadcastMaster_AppEmployee_DeletedBy REFERENCES dbo.AppEmployee (EmployeeID),
    CONSTRAINT CK_AppBroadcastMaster_Priority CHECK (Priority BETWEEN 1 AND 3),
    CONSTRAINT CK_AppBroadcastMaster_Status CHECK (Status BETWEEN 1 AND 5),
    CONSTRAINT CK_AppBroadcastMaster_Expiry CHECK (ExpiresUtc IS NULL OR ExpiresUtc > ISNULL(ScheduledUtc, CreatedUtc)),
    CONSTRAINT CK_AppBroadcastMaster_Attachment CHECK ((AttachmentPath IS NULL AND AttachmentSha256 IS NULL)
               OR (AttachmentPath IS NOT NULL AND AttachmentSha256 IS NOT NULL AND LEN(AttachmentSha256) = 64
                   AND AttachmentSha256 COLLATE Latin1_General_BIN NOT LIKE '%[^0-9a-f]%'
                   AND AttachmentPath NOT LIKE N'%..%' AND AttachmentPath NOT LIKE N'%:%'))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppBroadcastMaster_RowNo' AND object_id = OBJECT_ID(N'dbo.AppBroadcastMaster'))
    CREATE UNIQUE CLUSTERED INDEX UX_AppBroadcastMaster_RowNo ON dbo.AppBroadcastMaster (RowNo);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppBroadcastMaster_Due' AND object_id = OBJECT_ID(N'dbo.AppBroadcastMaster'))
    CREATE NONCLUSTERED INDEX IX_AppBroadcastMaster_Due ON dbo.AppBroadcastMaster (ScheduledUtc) INCLUDE (Status, Priority) WHERE Status IN (1, 2);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppBroadcastMaster_SenderEmployeeID_CreatedUtc' AND object_id = OBJECT_ID(N'dbo.AppBroadcastMaster'))
    CREATE NONCLUSTERED INDEX IX_AppBroadcastMaster_SenderEmployeeID_CreatedUtc ON dbo.AppBroadcastMaster (SenderEmployeeID, CreatedUtc DESC) INCLUDE (Status, Title);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppBroadcastMaster_CreatedUtc' AND object_id = OBJECT_ID(N'dbo.AppBroadcastMaster'))
    CREATE NONCLUSTERED INDEX IX_AppBroadcastMaster_CreatedUtc ON dbo.AppBroadcastMaster (CreatedUtc) INCLUDE (Status, ExpiresUtc);
GO

-- ---------------------------------------------------------------- Resolved recipients
IF OBJECT_ID(N'dbo.AppBroadcastRecipient', N'U') IS NULL
CREATE TABLE dbo.AppBroadcastRecipient
(
    BroadcastID UNIQUEIDENTIFIER NOT NULL CONSTRAINT FK_AppBroadcastRecipient_AppBroadcastMaster REFERENCES dbo.AppBroadcastMaster (BroadcastID),
    EmployeeID  INT              NOT NULL CONSTRAINT FK_AppBroadcastRecipient_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    ResolvedUtc DATETIME2(3)     NOT NULL CONSTRAINT DF_AppBroadcastRecipient_ResolvedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT PK_AppBroadcastRecipient PRIMARY KEY (BroadcastID, EmployeeID)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppBroadcastRecipient_EmployeeID' AND object_id = OBJECT_ID(N'dbo.AppBroadcastRecipient'))
    CREATE NONCLUSTERED INDEX IX_AppBroadcastRecipient_EmployeeID ON dbo.AppBroadcastRecipient (EmployeeID, ResolvedUtc) INCLUDE (BroadcastID);
GO

-- ---------------------------------------------------------------- Saved recipient lists ("employee groups")
IF OBJECT_ID(N'dbo.AppBroadcastGroup', N'U') IS NULL
CREATE TABLE dbo.AppBroadcastGroup
(
    GroupID         INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppBroadcastGroup PRIMARY KEY,
    GroupName       NVARCHAR(100)  NOT NULL,
    Description     NVARCHAR(300)  NULL,
    OwnerEmployeeID INT            NULL CONSTRAINT FK_AppBroadcastGroup_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),  -- NULL = organisation group
    IsShared        BIT            NOT NULL CONSTRAINT DF_AppBroadcastGroup_IsShared DEFAULT (0),
    IsActive        BIT            NOT NULL CONSTRAINT DF_AppBroadcastGroup_IsActive DEFAULT (1),
    CreatedUtc      DATETIME2(3)   NOT NULL CONSTRAINT DF_AppBroadcastGroup_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedUtc      DATETIME2(3)   NULL
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppBroadcastGroup_Owner_Name' AND object_id = OBJECT_ID(N'dbo.AppBroadcastGroup'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_AppBroadcastGroup_Owner_Name ON dbo.AppBroadcastGroup (OwnerEmployeeID, GroupName) WHERE IsActive = 1;
GO
IF OBJECT_ID(N'dbo.AppBroadcastGroupMember', N'U') IS NULL
CREATE TABLE dbo.AppBroadcastGroupMember
(
    GroupID           INT          NOT NULL CONSTRAINT FK_AppBroadcastGroupMember_AppBroadcastGroup REFERENCES dbo.AppBroadcastGroup (GroupID),
    EmployeeID        INT          NOT NULL CONSTRAINT FK_AppBroadcastGroupMember_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    AddedUtc          DATETIME2(3) NOT NULL CONSTRAINT DF_AppBroadcastGroupMember_AddedUtc DEFAULT (SYSUTCDATETIME()),
    AddedByEmployeeID INT          NULL CONSTRAINT FK_AppBroadcastGroupMember_AppEmployee_AddedBy REFERENCES dbo.AppEmployee (EmployeeID),
    CONSTRAINT PK_AppBroadcastGroupMember PRIMARY KEY (GroupID, EmployeeID)
);
GO

-- ---------------------------------------------------------------- Delivery attempts (push / inbox)
IF OBJECT_ID(N'dbo.AppBroadcastDelivery', N'U') IS NULL
CREATE TABLE dbo.AppBroadcastDelivery
(
    DeliveryID       BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppBroadcastDelivery PRIMARY KEY,
    BroadcastID      UNIQUEIDENTIFIER NOT NULL,
    EmployeeID       INT              NOT NULL,
    DeviceID         UNIQUEIDENTIFIER NULL,
    Channel          VARCHAR(10)      NOT NULL,
    Attempt          INT              NOT NULL CONSTRAINT DF_AppBroadcastDelivery_Attempt DEFAULT (1),
    ProviderResponse NVARCHAR(500)    NULL,
    Status           TINYINT          NOT NULL CONSTRAINT DF_AppBroadcastDelivery_Status DEFAULT (1),
    AttemptUtc       DATETIME2(3)     NOT NULL CONSTRAINT DF_AppBroadcastDelivery_AttemptUtc DEFAULT (SYSUTCDATETIME()),
    NextAttemptUtc   DATETIME2(3)     NULL,       -- retry back-off (BroadcastMaxRetries)
    DeliveredUtc     DATETIME2(3)     NULL,
    RetryCount       INT              NOT NULL CONSTRAINT DF_AppBroadcastDelivery_RetryCount DEFAULT (0),
    CONSTRAINT FK_AppBroadcastDelivery_AppBroadcastRecipient FOREIGN KEY (BroadcastID, EmployeeID)
               REFERENCES dbo.AppBroadcastRecipient (BroadcastID, EmployeeID),
    CONSTRAINT CK_AppBroadcastDelivery_Channel CHECK (Channel IN ('push', 'inbox')),
    CONSTRAINT CK_AppBroadcastDelivery_Status CHECK (Status BETWEEN 1 AND 4),
    CONSTRAINT CK_AppBroadcastDelivery_Counts CHECK (Attempt >= 1 AND RetryCount >= 0),
    CONSTRAINT CK_AppBroadcastDelivery_Delivered CHECK (Status <> 4 OR DeliveredUtc IS NOT NULL)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppBroadcastDelivery_BroadcastID_EmployeeID' AND object_id = OBJECT_ID(N'dbo.AppBroadcastDelivery'))
    CREATE NONCLUSTERED INDEX IX_AppBroadcastDelivery_BroadcastID_EmployeeID ON dbo.AppBroadcastDelivery (BroadcastID, EmployeeID) INCLUDE (Channel, Status, DeliveredUtc);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppBroadcastDelivery_Retry' AND object_id = OBJECT_ID(N'dbo.AppBroadcastDelivery'))
    CREATE NONCLUSTERED INDEX IX_AppBroadcastDelivery_Retry ON dbo.AppBroadcastDelivery (NextAttemptUtc) INCLUDE (BroadcastID, EmployeeID, RetryCount) WHERE Status IN (1, 3);
-- at most one "delivered to app" row per recipient
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppBroadcastDelivery_DeliveredToApp' AND object_id = OBJECT_ID(N'dbo.AppBroadcastDelivery'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_AppBroadcastDelivery_DeliveredToApp ON dbo.AppBroadcastDelivery (BroadcastID, EmployeeID) WHERE Status = 4;
GO

-- ---------------------------------------------------------------- Read receipts / acknowledgments (one per recipient)
IF OBJECT_ID(N'dbo.AppBroadcastReadReceipt', N'U') IS NULL
CREATE TABLE dbo.AppBroadcastReadReceipt
(
    BroadcastID       UNIQUEIDENTIFIER NOT NULL,
    EmployeeID        INT              NOT NULL,
    ReadUtc           DATETIME2(3)     NULL,       -- device time
    ServerReceivedUtc DATETIME2(3)     NOT NULL CONSTRAINT DF_AppBroadcastReadReceipt_ServerReceivedUtc DEFAULT (SYSUTCDATETIME()),
    DeviceID          UNIQUEIDENTIFIER NULL,
    CONSTRAINT PK_AppBroadcastReadReceipt PRIMARY KEY (BroadcastID, EmployeeID),
    CONSTRAINT FK_AppBroadcastReadReceipt_AppBroadcastRecipient FOREIGN KEY (BroadcastID, EmployeeID)
               REFERENCES dbo.AppBroadcastRecipient (BroadcastID, EmployeeID)
);
GO
IF OBJECT_ID(N'dbo.AppBroadcastAcknowledgment', N'U') IS NULL
CREATE TABLE dbo.AppBroadcastAcknowledgment
(
    BroadcastID       UNIQUEIDENTIFIER NOT NULL,
    EmployeeID        INT              NOT NULL,
    AckID             UNIQUEIDENTIFIER NOT NULL,   -- client id ⇒ idempotent
    AckUtc            DATETIME2(3)     NULL,       -- device time
    ServerReceivedUtc DATETIME2(3)     NOT NULL CONSTRAINT DF_AppBroadcastAcknowledgment_ServerReceivedUtc DEFAULT (SYSUTCDATETIME()),
    DeviceID          UNIQUEIDENTIFIER NULL,
    CONSTRAINT PK_AppBroadcastAcknowledgment PRIMARY KEY (BroadcastID, EmployeeID),
    CONSTRAINT UX_AppBroadcastAcknowledgment_AckID UNIQUE (AckID),
    CONSTRAINT FK_AppBroadcastAcknowledgment_AppBroadcastRecipient FOREIGN KEY (BroadcastID, EmployeeID)
               REFERENCES dbo.AppBroadcastRecipient (BroadcastID, EmployeeID)
);
GO

-- ---------------------------------------------------------------- Retention
IF OBJECT_ID(N'dbo.usp_Retention_PurgeBroadcasts', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Retention_PurgeBroadcasts;
GO
/* Deletes finished broadcasts (Status Sent/Cancelled/Expired) created before @CutoffUtc together with their recipients,
   delivery attempts, read receipts and acknowledgments. @CutoffUtc NULL = now - BroadcastRetentionDays (default 365);
   refused when newer than that or newer than now - 365 days. Attachment files must be deleted by the worker using the
   returned paths. Must not run inside a caller transaction.
   RS1: BroadcastID, AttachmentPath (only rows with an attachment) · RS2 (1 row): RetentionRunID, BroadcastsDeleted INT, RowsDeleted BIGINT, CutoffUtc */
CREATE PROCEDURE dbo.usp_Retention_PurgeBroadcasts
    @CutoffUtc DATETIME2(3) = NULL,
    @MaxBroadcasts INT      = 500
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF @@TRANCOUNT > 0 THROW 50600, N'Retention procedures must not run inside a transaction.', 1;
    IF @MaxBroadcasts IS NULL OR @MaxBroadcasts NOT BETWEEN 1 AND 100000 THROW 50640, N'@MaxBroadcasts must be between 1 and 100000.', 1;

    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @Days INT = dbo.ufn_AppSettings_GetInt('BroadcastRetentionDays', NULL, 365);
    IF @Days < 365 SET @Days = 365;
    DECLARE @Limit DATETIME2(3) = DATEADD(DAY, -@Days, @Now);
    DECLARE @RunID BIGINT, @Total BIGINT = 0, @Count INT = 0, @Msg NVARCHAR(2000);
    DECLARE @Victims TABLE (BroadcastID UNIQUEIDENTIFIER PRIMARY KEY, AttachmentPath NVARCHAR(400) NULL);
    SET @CutoffUtc = ISNULL(@CutoffUtc, @Limit);

    INSERT dbo.AppRetentionRun (JobName, CutoffUtc, BatchSize) VALUES ('PurgeBroadcasts', @CutoffUtc, @MaxBroadcasts);
    SET @RunID = SCOPE_IDENTITY();

    IF @CutoffUtc > @Limit
    BEGIN
        SET @Msg = N'Refused: cutoff is newer than BroadcastRetentionDays (' + CONVERT(NVARCHAR(10), @Days) + N' days, minimum 365).';
        UPDATE dbo.AppRetentionRun SET Status = 'Refused', FinishedUtc = SYSUTCDATETIME(), Message = @Msg WHERE RetentionRunID = @RunID;
        THROW 50641, @Msg, 1;
    END

    BEGIN TRY
        BEGIN TRANSACTION;
        INSERT @Victims (BroadcastID, AttachmentPath)
        SELECT TOP (@MaxBroadcasts) b.BroadcastID, b.AttachmentPath
        FROM dbo.AppBroadcastMaster AS b
        WHERE b.CreatedUtc < @CutoffUtc AND b.Status IN (3, 4, 5)
        ORDER BY b.RowNo;
        SET @Count = @@ROWCOUNT;

        DELETE x FROM dbo.AppBroadcastDelivery AS x JOIN @Victims AS v ON v.BroadcastID = x.BroadcastID;       SET @Total += @@ROWCOUNT;
        DELETE x FROM dbo.AppBroadcastReadReceipt AS x JOIN @Victims AS v ON v.BroadcastID = x.BroadcastID;    SET @Total += @@ROWCOUNT;
        DELETE x FROM dbo.AppBroadcastAcknowledgment AS x JOIN @Victims AS v ON v.BroadcastID = x.BroadcastID; SET @Total += @@ROWCOUNT;
        DELETE x FROM dbo.AppBroadcastRecipient AS x JOIN @Victims AS v ON v.BroadcastID = x.BroadcastID;      SET @Total += @@ROWCOUNT;
        DELETE x FROM dbo.AppBroadcastMaster AS x JOIN @Victims AS v ON v.BroadcastID = x.BroadcastID;         SET @Total += @@ROWCOUNT;
        COMMIT TRANSACTION;

        UPDATE dbo.AppRetentionRun SET Status = 'Succeeded', FinishedUtc = SYSUTCDATETIME(), RowsAffected = @Total, BatchesRun = 1
         WHERE RetentionRunID = @RunID;
        SELECT BroadcastID, AttachmentPath FROM @Victims WHERE AttachmentPath IS NOT NULL;
        SELECT @RunID AS RetentionRunID, @Count AS BroadcastsDeleted, @Total AS RowsDeleted, @CutoffUtc AS CutoffUtc;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        SET @Msg = LEFT(ERROR_MESSAGE(), 2000);
        UPDATE dbo.AppRetentionRun SET Status = 'Failed', FinishedUtc = SYSUTCDATETIME(), Message = @Msg WHERE RetentionRunID = @RunID;
        THROW;
    END CATCH
END;
GO
