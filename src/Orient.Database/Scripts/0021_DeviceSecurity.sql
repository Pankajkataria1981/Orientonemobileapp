-- =====================================================================================================
-- 0021_DeviceSecurity.sql  —  Enterprise module M5: connectivity, GPS-integrity and device-security events,
-- alert types 19-25 (AppAlert CK widened to 1..30), append-only alert resolution history, archive + retention.
-- Table script (apply once). SQL Server 2014 (compatibility level 120). Idempotent: safe to re-run.
-- Binding design: docs/ENTERPRISE_MODULES_DESIGN.md §3.
--   * Every event table: client EventID (UNIQUEIDENTIFIER PRIMARY KEY NONCLUSTERED = idempotency key) + RowNo clustered.
--   * Display text for any connectivity loss: "Connectivity interrupted — reason not confirmed" (never "data switched off").
--   * Spec "AppSecurityAlert" ≡ AppAlert (security AlertTypes); "AppSecurityAlertResolution" ≡ AppAlertResolution.
--   * New AlertType values: 19 ConnectivityGap, 20 GpsGapDuringDuty, 21 LocationPermissionRevoked,
--     22 SuspiciousLocationJump, 23 SalarySlipAccessFailure, 24 PermissionEscalation, 25 LeavePendingTooLong.
--   * Retention: dbo.usp_Retention_ArchiveDeviceEvents moves rows older than AuditRetentionDays (>= 365) to archive.*.
-- Error numbers 50630-50639 (retention), 50240-50249 (triggers).
-- =====================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- ---------------------------------------------------------------- AppAlert: AlertType 1..30
IF EXISTS (SELECT 1 FROM sys.check_constraints
           WHERE name = N'CK_AppAlert_AlertType' AND parent_object_id = OBJECT_ID(N'dbo.AppAlert')
             AND REPLACE(REPLACE(definition, N' ', N''), N'[', N'') NOT LIKE N'%<=(30)%')
    ALTER TABLE dbo.AppAlert DROP CONSTRAINT CK_AppAlert_AlertType;
GO
IF OBJECT_ID(N'dbo.CK_AppAlert_AlertType', N'C') IS NULL
    ALTER TABLE dbo.AppAlert WITH CHECK ADD CONSTRAINT CK_AppAlert_AlertType CHECK (AlertType BETWEEN 1 AND 30);
GO

-- ---------------------------------------------------------------- Alert status history (append-only)
IF OBJECT_ID(N'dbo.AppAlertResolution', N'U') IS NULL
CREATE TABLE dbo.AppAlertResolution
(
    AlertResolutionID BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppAlertResolution PRIMARY KEY,
    AlertID           BIGINT         NOT NULL CONSTRAINT FK_AppAlertResolution_AppAlert REFERENCES dbo.AppAlert (AlertID),
    FromStatus        TINYINT        NULL,      -- AlertStatus
    ToStatus          TINYINT        NOT NULL,
    ByEmployeeID      INT            NULL CONSTRAINT FK_AppAlertResolution_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),  -- NULL = system
    Remarks           NVARCHAR(1000) NULL,
    ChangedUtc        DATETIME2(3)   NOT NULL CONSTRAINT DF_AppAlertResolution_ChangedUtc DEFAULT (SYSUTCDATETIME()),
    IpAddress         VARCHAR(45)    NULL,
    CONSTRAINT CK_AppAlertResolution_ToStatus CHECK (ToStatus BETWEEN 1 AND 4),
    CONSTRAINT CK_AppAlertResolution_FromStatus CHECK (FromStatus IS NULL OR FromStatus BETWEEN 1 AND 4)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppAlertResolution_AlertID_ChangedUtc' AND object_id = OBJECT_ID(N'dbo.AppAlertResolution'))
    CREATE NONCLUSTERED INDEX IX_AppAlertResolution_AlertID_ChangedUtc ON dbo.AppAlertResolution (AlertID, ChangedUtc);
GO

-- ---------------------------------------------------------------- Connectivity events
IF OBJECT_ID(N'dbo.AppConnectivityEvent', N'U') IS NULL
CREATE TABLE dbo.AppConnectivityEvent
(
    EventID           UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_AppConnectivityEvent PRIMARY KEY NONCLUSTERED,
    RowNo             BIGINT IDENTITY(1,1) NOT NULL,
    EmployeeID        INT              NOT NULL CONSTRAINT FK_AppConnectivityEvent_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    DeviceID          UNIQUEIDENTIFIER NULL,
    DutySessionID     UNIQUEIDENTIFIER NULL,     -- logical (offline events may precede the duty row)
    EventType         VARCHAR(40)      NOT NULL,
    NetworkType       VARCHAR(20)      NULL,
    InternetAvailable BIT              NULL,
    SyncPendingCount  INT              NULL,
    Diagnostic        NVARCHAR(500)    NULL,
    DeviceTimeUtc     DATETIME2(3)     NULL,
    ServerReceivedUtc DATETIME2(3)     NOT NULL CONSTRAINT DF_AppConnectivityEvent_ServerReceivedUtc DEFAULT (SYSUTCDATETIME()),
    BatteryPercent    TINYINT          NULL,
    AppVersion        VARCHAR(30)      NULL,
    CONSTRAINT CK_AppConnectivityEvent_EventType CHECK (EventType IN ('MobileDataLost', 'MobileDataRestored', 'WifiDisconnected', 'WifiConnected',
               'InternetUnavailable', 'InternetRestored', 'ApiConnectionFailed', 'ServerUnreachable', 'SyncDelayed')),
    CONSTRAINT CK_AppConnectivityEvent_BatteryPercent CHECK (BatteryPercent IS NULL OR BatteryPercent <= 100),
    CONSTRAINT CK_AppConnectivityEvent_SyncPendingCount CHECK (SyncPendingCount IS NULL OR SyncPendingCount >= 0)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppConnectivityEvent_RowNo' AND object_id = OBJECT_ID(N'dbo.AppConnectivityEvent'))
    CREATE UNIQUE CLUSTERED INDEX UX_AppConnectivityEvent_RowNo ON dbo.AppConnectivityEvent (RowNo);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppConnectivityEvent_EmployeeID_DeviceTimeUtc' AND object_id = OBJECT_ID(N'dbo.AppConnectivityEvent'))
    CREATE NONCLUSTERED INDEX IX_AppConnectivityEvent_EmployeeID_DeviceTimeUtc ON dbo.AppConnectivityEvent (EmployeeID, DeviceTimeUtc)
        INCLUDE (EventType, DeviceID, DutySessionID, InternetAvailable, NetworkType);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppConnectivityEvent_ServerReceivedUtc' AND object_id = OBJECT_ID(N'dbo.AppConnectivityEvent'))
    CREATE NONCLUSTERED INDEX IX_AppConnectivityEvent_ServerReceivedUtc ON dbo.AppConnectivityEvent (ServerReceivedUtc) INCLUDE (EmployeeID, EventType);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppConnectivityEvent_DutySessionID' AND object_id = OBJECT_ID(N'dbo.AppConnectivityEvent'))
    CREATE NONCLUSTERED INDEX IX_AppConnectivityEvent_DutySessionID ON dbo.AppConnectivityEvent (DutySessionID, DeviceTimeUtc) INCLUDE (EventType) WHERE DutySessionID IS NOT NULL;
GO

-- ---------------------------------------------------------------- GPS integrity events (device-reported 'D' or server-derived 'S')
IF OBJECT_ID(N'dbo.AppGPSIntegrityEvent', N'U') IS NULL
CREATE TABLE dbo.AppGPSIntegrityEvent
(
    EventID           UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_AppGPSIntegrityEvent PRIMARY KEY NONCLUSTERED,
    RowNo             BIGINT IDENTITY(1,1) NOT NULL,
    EmployeeID        INT              NOT NULL CONSTRAINT FK_AppGPSIntegrityEvent_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    DeviceID          UNIQUEIDENTIFIER NULL,
    DutySessionID     UNIQUEIDENTIFIER NULL,
    EventType         VARCHAR(40)      NOT NULL,
    Cause             VARCHAR(20)      NULL,
    Latitude          DECIMAL(9,6)     NULL,      -- only when a real fix exists
    Longitude         DECIMAL(9,6)     NULL,
    Accuracy          DECIMAL(9,2)     NULL,
    RiskLevel         TINYINT          NOT NULL CONSTRAINT DF_AppGPSIntegrityEvent_RiskLevel DEFAULT (1),  -- 1 Normal 2 Uncertain 3 Suspicious 4 HighRisk 5 RequiresManualReview
    ReasonCodes       VARCHAR(200)     NULL,
    Source            CHAR(1)          NOT NULL CONSTRAINT DF_AppGPSIntegrityEvent_Source DEFAULT ('D'),
    DeviceTimeUtc     DATETIME2(3)     NULL,
    ServerReceivedUtc DATETIME2(3)     NOT NULL CONSTRAINT DF_AppGPSIntegrityEvent_ServerReceivedUtc DEFAULT (SYSUTCDATETIME()),
    BatteryPercent    TINYINT          NULL,
    AppVersion        VARCHAR(30)      NULL,
    CONSTRAINT CK_AppGPSIntegrityEvent_EventType CHECK (EventType IN ('PermissionDenied', 'PermissionRevoked', 'LocationServiceOff', 'FixUnavailable',
               'AccuracyLow', 'UpdateDelayed', 'BackgroundRestricted', 'LocationRestored', 'MockLocationFlag', 'ImpossibleSpeed',
               'SuspiciousJump', 'RepeatedIdenticalFix', 'TimestampInconsistent', 'EvidenceDisagreement')),
    CONSTRAINT CK_AppGPSIntegrityEvent_Cause CHECK (Cause IS NULL OR Cause IN ('UserPermission', 'DeviceSetting', 'SignalLoss', 'BackgroundRestriction', 'Unknown')),
    CONSTRAINT CK_AppGPSIntegrityEvent_RiskLevel CHECK (RiskLevel BETWEEN 1 AND 5),
    CONSTRAINT CK_AppGPSIntegrityEvent_Source CHECK (Source IN ('D', 'S')),
    CONSTRAINT CK_AppGPSIntegrityEvent_Coordinates CHECK ((Latitude IS NULL AND Longitude IS NULL)
               OR (Latitude BETWEEN -90 AND 90 AND Longitude BETWEEN -180 AND 180)),
    CONSTRAINT CK_AppGPSIntegrityEvent_Accuracy CHECK (Accuracy IS NULL OR Accuracy >= 0),
    CONSTRAINT CK_AppGPSIntegrityEvent_BatteryPercent CHECK (BatteryPercent IS NULL OR BatteryPercent <= 100)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppGPSIntegrityEvent_RowNo' AND object_id = OBJECT_ID(N'dbo.AppGPSIntegrityEvent'))
    CREATE UNIQUE CLUSTERED INDEX UX_AppGPSIntegrityEvent_RowNo ON dbo.AppGPSIntegrityEvent (RowNo);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppGPSIntegrityEvent_EmployeeID_DeviceTimeUtc' AND object_id = OBJECT_ID(N'dbo.AppGPSIntegrityEvent'))
    CREATE NONCLUSTERED INDEX IX_AppGPSIntegrityEvent_EmployeeID_DeviceTimeUtc ON dbo.AppGPSIntegrityEvent (EmployeeID, DeviceTimeUtc)
        INCLUDE (EventType, RiskLevel, Source, DeviceID, DutySessionID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppGPSIntegrityEvent_ServerReceivedUtc' AND object_id = OBJECT_ID(N'dbo.AppGPSIntegrityEvent'))
    CREATE NONCLUSTERED INDEX IX_AppGPSIntegrityEvent_ServerReceivedUtc ON dbo.AppGPSIntegrityEvent (ServerReceivedUtc) INCLUDE (EmployeeID, EventType, RiskLevel);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppGPSIntegrityEvent_Risk' AND object_id = OBJECT_ID(N'dbo.AppGPSIntegrityEvent'))
    CREATE NONCLUSTERED INDEX IX_AppGPSIntegrityEvent_Risk ON dbo.AppGPSIntegrityEvent (RiskLevel, ServerReceivedUtc) INCLUDE (EmployeeID, EventType) WHERE RiskLevel >= 3;
GO

-- ---------------------------------------------------------------- Device security indicators (root/tamper: indicators only)
IF OBJECT_ID(N'dbo.AppDeviceSecurityEvent', N'U') IS NULL
CREATE TABLE dbo.AppDeviceSecurityEvent
(
    EventID           UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_AppDeviceSecurityEvent PRIMARY KEY NONCLUSTERED,
    RowNo             BIGINT IDENTITY(1,1) NOT NULL,
    EmployeeID        INT              NOT NULL CONSTRAINT FK_AppDeviceSecurityEvent_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    DeviceID          UNIQUEIDENTIFIER NULL,
    DutySessionID     UNIQUEIDENTIFIER NULL,
    EventType         VARCHAR(40)      NOT NULL,
    Details           NVARCHAR(1000)   NULL,
    Severity          TINYINT          NOT NULL CONSTRAINT DF_AppDeviceSecurityEvent_Severity DEFAULT (1),  -- AlertSeverity 1-4
    DeviceTimeUtc     DATETIME2(3)     NULL,
    ServerReceivedUtc DATETIME2(3)     NOT NULL CONSTRAINT DF_AppDeviceSecurityEvent_ServerReceivedUtc DEFAULT (SYSUTCDATETIME()),
    BatteryPercent    TINYINT          NULL,
    AppVersion        VARCHAR(30)      NULL,
    CONSTRAINT CK_AppDeviceSecurityEvent_EventType CHECK (EventType IN ('RootIndicator', 'DebuggerAttached', 'AppTampered', 'IntegrityCheckFailed',
               'IntegrityCheckPassed', 'DeveloperOptionsOn', 'ClockChanged', 'PermissionChanged')),
    CONSTRAINT CK_AppDeviceSecurityEvent_Severity CHECK (Severity BETWEEN 1 AND 4),
    CONSTRAINT CK_AppDeviceSecurityEvent_BatteryPercent CHECK (BatteryPercent IS NULL OR BatteryPercent <= 100)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppDeviceSecurityEvent_RowNo' AND object_id = OBJECT_ID(N'dbo.AppDeviceSecurityEvent'))
    CREATE UNIQUE CLUSTERED INDEX UX_AppDeviceSecurityEvent_RowNo ON dbo.AppDeviceSecurityEvent (RowNo);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppDeviceSecurityEvent_EmployeeID_DeviceTimeUtc' AND object_id = OBJECT_ID(N'dbo.AppDeviceSecurityEvent'))
    CREATE NONCLUSTERED INDEX IX_AppDeviceSecurityEvent_EmployeeID_DeviceTimeUtc ON dbo.AppDeviceSecurityEvent (EmployeeID, DeviceTimeUtc)
        INCLUDE (EventType, Severity, DeviceID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppDeviceSecurityEvent_ServerReceivedUtc' AND object_id = OBJECT_ID(N'dbo.AppDeviceSecurityEvent'))
    CREATE NONCLUSTERED INDEX IX_AppDeviceSecurityEvent_ServerReceivedUtc ON dbo.AppDeviceSecurityEvent (ServerReceivedUtc) INCLUDE (EmployeeID, EventType, Severity);
GO

-- ---------------------------------------------------------------- Archive tables (no triggers / FKs / CHECKs: DELETE ... OUTPUT INTO target)
IF SCHEMA_ID(N'archive') IS NULL EXEC (N'CREATE SCHEMA archive AUTHORIZATION dbo;');
GO
IF OBJECT_ID(N'archive.AppConnectivityEventArchive', N'U') IS NULL
CREATE TABLE archive.AppConnectivityEventArchive
(
    EventID           UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_AppConnectivityEventArchive PRIMARY KEY NONCLUSTERED,
    RowNo             BIGINT           NOT NULL,
    EmployeeID        INT              NOT NULL,
    DeviceID          UNIQUEIDENTIFIER NULL,
    DutySessionID     UNIQUEIDENTIFIER NULL,
    EventType         VARCHAR(40)      NOT NULL,
    NetworkType       VARCHAR(20)      NULL,
    InternetAvailable BIT              NULL,
    SyncPendingCount  INT              NULL,
    Diagnostic        NVARCHAR(500)    NULL,
    DeviceTimeUtc     DATETIME2(3)     NULL,
    ServerReceivedUtc DATETIME2(3)     NOT NULL,
    BatteryPercent    TINYINT          NULL,
    AppVersion        VARCHAR(30)      NULL,
    ArchivedUtc       DATETIME2(3)     NOT NULL CONSTRAINT DF_AppConnectivityEventArchive_ArchivedUtc DEFAULT (SYSUTCDATETIME())
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppConnectivityEventArchive_RowNo' AND object_id = OBJECT_ID(N'archive.AppConnectivityEventArchive'))
    CREATE UNIQUE CLUSTERED INDEX UX_AppConnectivityEventArchive_RowNo ON archive.AppConnectivityEventArchive (RowNo);
GO
IF OBJECT_ID(N'archive.AppGPSIntegrityEventArchive', N'U') IS NULL
CREATE TABLE archive.AppGPSIntegrityEventArchive
(
    EventID           UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_AppGPSIntegrityEventArchive PRIMARY KEY NONCLUSTERED,
    RowNo             BIGINT           NOT NULL,
    EmployeeID        INT              NOT NULL,
    DeviceID          UNIQUEIDENTIFIER NULL,
    DutySessionID     UNIQUEIDENTIFIER NULL,
    EventType         VARCHAR(40)      NOT NULL,
    Cause             VARCHAR(20)      NULL,
    Latitude          DECIMAL(9,6)     NULL,
    Longitude         DECIMAL(9,6)     NULL,
    Accuracy          DECIMAL(9,2)     NULL,
    RiskLevel         TINYINT          NOT NULL,
    ReasonCodes       VARCHAR(200)     NULL,
    Source            CHAR(1)          NOT NULL,
    DeviceTimeUtc     DATETIME2(3)     NULL,
    ServerReceivedUtc DATETIME2(3)     NOT NULL,
    BatteryPercent    TINYINT          NULL,
    AppVersion        VARCHAR(30)      NULL,
    ArchivedUtc       DATETIME2(3)     NOT NULL CONSTRAINT DF_AppGPSIntegrityEventArchive_ArchivedUtc DEFAULT (SYSUTCDATETIME())
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppGPSIntegrityEventArchive_RowNo' AND object_id = OBJECT_ID(N'archive.AppGPSIntegrityEventArchive'))
    CREATE UNIQUE CLUSTERED INDEX UX_AppGPSIntegrityEventArchive_RowNo ON archive.AppGPSIntegrityEventArchive (RowNo);
GO
IF OBJECT_ID(N'archive.AppDeviceSecurityEventArchive', N'U') IS NULL
CREATE TABLE archive.AppDeviceSecurityEventArchive
(
    EventID           UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_AppDeviceSecurityEventArchive PRIMARY KEY NONCLUSTERED,
    RowNo             BIGINT           NOT NULL,
    EmployeeID        INT              NOT NULL,
    DeviceID          UNIQUEIDENTIFIER NULL,
    DutySessionID     UNIQUEIDENTIFIER NULL,
    EventType         VARCHAR(40)      NOT NULL,
    Details           NVARCHAR(1000)   NULL,
    Severity          TINYINT          NOT NULL,
    DeviceTimeUtc     DATETIME2(3)     NULL,
    ServerReceivedUtc DATETIME2(3)     NOT NULL,
    BatteryPercent    TINYINT          NULL,
    AppVersion        VARCHAR(30)      NULL,
    ArchivedUtc       DATETIME2(3)     NOT NULL CONSTRAINT DF_AppDeviceSecurityEventArchive_ArchivedUtc DEFAULT (SYSUTCDATETIME())
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppDeviceSecurityEventArchive_RowNo' AND object_id = OBJECT_ID(N'archive.AppDeviceSecurityEventArchive'))
    CREATE UNIQUE CLUSTERED INDEX UX_AppDeviceSecurityEventArchive_RowNo ON archive.AppDeviceSecurityEventArchive (RowNo);
GO

-- ---------------------------------------------------------------- Triggers
IF OBJECT_ID(N'dbo.TR_AppAlertResolution_BlockModify', N'TR') IS NOT NULL DROP TRIGGER dbo.TR_AppAlertResolution_BlockModify;
GO
CREATE TRIGGER dbo.TR_AppAlertResolution_BlockModify ON dbo.AppAlertResolution
INSTEAD OF UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50240, N'AppAlertResolution is append-only: UPDATE and DELETE are not permitted.', 1;
END;
GO

-- ---------------------------------------------------------------- Retention
IF OBJECT_ID(N'dbo.usp_Retention_ArchiveDeviceEvents', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Retention_ArchiveDeviceEvents;
GO
/* Moves AppConnectivityEvent, AppGPSIntegrityEvent and AppDeviceSecurityEvent rows with ServerReceivedUtc < @CutoffUtc into the
   archive.* tables (DELETE ... OUTPUT INTO, one transaction per batch). @CutoffUtc NULL = now - AuditRetentionDays
   (default 730; never below 365); a newer cutoff is refused. Must not run inside a caller transaction.
   Result set (1 row): RetentionRunID, RowsMoved BIGINT, Batches INT, CutoffUtc */
CREATE PROCEDURE dbo.usp_Retention_ArchiveDeviceEvents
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
    DECLARE @RunID BIGINT, @Rows INT, @Total BIGINT = 0, @Batches INT = 0, @Msg NVARCHAR(2000), @Table TINYINT = 1;
    SET @CutoffUtc = ISNULL(@CutoffUtc, @Limit);

    INSERT dbo.AppRetentionRun (JobName, CutoffUtc, BatchSize) VALUES ('ArchiveDeviceEvents', @CutoffUtc, @BatchSize);
    SET @RunID = SCOPE_IDENTITY();

    IF @CutoffUtc > @Limit
    BEGIN
        SET @Msg = N'Refused: cutoff is newer than AuditRetentionDays (' + CONVERT(NVARCHAR(10), @Days) + N' days, minimum 365).';
        UPDATE dbo.AppRetentionRun SET Status = 'Refused', FinishedUtc = SYSUTCDATETIME(), Message = @Msg WHERE RetentionRunID = @RunID;
        THROW 50630, @Msg, 1;
    END

    BEGIN TRY
        WHILE @Table <= 3 AND (@MaxBatches IS NULL OR @Batches < @MaxBatches)
        BEGIN
            BEGIN TRANSACTION;
            IF @Table = 1
                DELETE TOP (@BatchSize) c
                OUTPUT deleted.EventID, deleted.RowNo, deleted.EmployeeID, deleted.DeviceID, deleted.DutySessionID, deleted.EventType,
                       deleted.NetworkType, deleted.InternetAvailable, deleted.SyncPendingCount, deleted.Diagnostic, deleted.DeviceTimeUtc,
                       deleted.ServerReceivedUtc, deleted.BatteryPercent, deleted.AppVersion, @Now
                INTO archive.AppConnectivityEventArchive (EventID, RowNo, EmployeeID, DeviceID, DutySessionID, EventType, NetworkType,
                       InternetAvailable, SyncPendingCount, Diagnostic, DeviceTimeUtc, ServerReceivedUtc, BatteryPercent, AppVersion, ArchivedUtc)
                FROM dbo.AppConnectivityEvent AS c
                WHERE c.ServerReceivedUtc < @CutoffUtc;
            ELSE IF @Table = 2
                DELETE TOP (@BatchSize) g
                OUTPUT deleted.EventID, deleted.RowNo, deleted.EmployeeID, deleted.DeviceID, deleted.DutySessionID, deleted.EventType,
                       deleted.Cause, deleted.Latitude, deleted.Longitude, deleted.Accuracy, deleted.RiskLevel, deleted.ReasonCodes, deleted.Source,
                       deleted.DeviceTimeUtc, deleted.ServerReceivedUtc, deleted.BatteryPercent, deleted.AppVersion, @Now
                INTO archive.AppGPSIntegrityEventArchive (EventID, RowNo, EmployeeID, DeviceID, DutySessionID, EventType, Cause, Latitude,
                       Longitude, Accuracy, RiskLevel, ReasonCodes, Source, DeviceTimeUtc, ServerReceivedUtc, BatteryPercent, AppVersion, ArchivedUtc)
                FROM dbo.AppGPSIntegrityEvent AS g
                WHERE g.ServerReceivedUtc < @CutoffUtc;
            ELSE
                DELETE TOP (@BatchSize) s
                OUTPUT deleted.EventID, deleted.RowNo, deleted.EmployeeID, deleted.DeviceID, deleted.DutySessionID, deleted.EventType,
                       deleted.Details, deleted.Severity, deleted.DeviceTimeUtc, deleted.ServerReceivedUtc, deleted.BatteryPercent, deleted.AppVersion, @Now
                INTO archive.AppDeviceSecurityEventArchive (EventID, RowNo, EmployeeID, DeviceID, DutySessionID, EventType, Details, Severity,
                       DeviceTimeUtc, ServerReceivedUtc, BatteryPercent, AppVersion, ArchivedUtc)
                FROM dbo.AppDeviceSecurityEvent AS s
                WHERE s.ServerReceivedUtc < @CutoffUtc;
            SET @Rows = @@ROWCOUNT;
            COMMIT TRANSACTION;

            SELECT @Total += @Rows, @Batches += 1;
            UPDATE dbo.AppRetentionRun SET RowsAffected = @Total, BatchesRun = @Batches WHERE RetentionRunID = @RunID;
            IF @Rows < @BatchSize SET @Table += 1;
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
