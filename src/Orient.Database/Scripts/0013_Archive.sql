-- =====================================================================================================
-- 0013_Archive.sql  —  Archive schema (same database).
-- SQL Server 2014 Standard has no table partitioning, so old GPS rows are MOVED in batches by
-- dbo.usp_Retention_ArchiveGps (DELETE ... OUTPUT INTO). The archive schema can be placed on its own filegroup
-- (see docs/DATABASE.md) or the table can later be moved to a separate OrientFieldForceArchive database.
-- The archive table must have no triggers, FKs or CHECK constraints (requirement of DELETE ... OUTPUT INTO).
-- Idempotent.
-- =====================================================================================================

-- Procedures/views/filtered indexes require these; set explicitly so the script is safe in sqlcmd/SSMS too.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF SCHEMA_ID(N'archive') IS NULL EXEC (N'CREATE SCHEMA archive AUTHORIZATION dbo;');
GO

IF OBJECT_ID(N'archive.AppEmployeeGPSLogArchive', N'U') IS NULL
CREATE TABLE archive.AppEmployeeGPSLogArchive
(
    GPSLogRowID             BIGINT           NOT NULL CONSTRAINT PK_AppEmployeeGPSLogArchive PRIMARY KEY CLUSTERED,
    GPSEventID              UNIQUEIDENTIFIER NOT NULL,
    EmployeeID              INT              NOT NULL,
    DeviceID                UNIQUEIDENTIFIER NOT NULL,
    DutySessionID           UNIQUEIDENTIFIER NULL,
    EventType               TINYINT          NOT NULL,
    Latitude                DECIMAL(9,6)     NULL,
    Longitude               DECIMAL(9,6)     NULL,
    AccuracyMeters          DECIMAL(8,2)     NULL,
    Speed                   DECIMAL(8,2)     NULL,
    Heading                 DECIMAL(8,2)     NULL,
    Altitude                DECIMAL(8,2)     NULL,
    DeviceCaptureTimeUtc    DATETIME2(3)     NOT NULL,
    FixTimeUtc              DATETIME2(3)     NULL,
    ServerReceivedTimeUtc   DATETIME2(3)     NOT NULL,
    BatteryLevel            TINYINT          NULL,
    ChargingStatus          BIT              NULL,
    LocationProvider        VARCHAR(20)      NULL,
    MockLocationSignal      BIT              NOT NULL,
    SyncStatus              TINYINT          NOT NULL,
    TrackingSettingsVersion BIGINT           NOT NULL,
    UploadBatchID           UNIQUEIDENTIFIER NULL,
    ArchivedUtc             DATETIME2(3)     NOT NULL CONSTRAINT DF_AppEmployeeGPSLogArchive_ArchivedUtc DEFAULT (SYSUTCDATETIME())
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppEmployeeGPSLogArchive_EmployeeID_DeviceCaptureTimeUtc' AND object_id = OBJECT_ID(N'archive.AppEmployeeGPSLogArchive'))
    CREATE NONCLUSTERED INDEX IX_AppEmployeeGPSLogArchive_EmployeeID_DeviceCaptureTimeUtc ON archive.AppEmployeeGPSLogArchive (EmployeeID, DeviceCaptureTimeUtc)
        INCLUDE (GPSEventID, EventType, Latitude, Longitude, AccuracyMeters, Speed, Heading, BatteryLevel, MockLocationSignal);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppEmployeeGPSLogArchive_DeviceCaptureTimeUtc' AND object_id = OBJECT_ID(N'archive.AppEmployeeGPSLogArchive'))
    CREATE NONCLUSTERED INDEX IX_AppEmployeeGPSLogArchive_DeviceCaptureTimeUtc ON archive.AppEmployeeGPSLogArchive (DeviceCaptureTimeUtc);
GO
