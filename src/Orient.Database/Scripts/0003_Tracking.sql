-- =====================================================================================================
-- 0003_Tracking.sql  —  GPS tracking (high volume), last location, upload batches, geo events, GPS TVP type
-- Idempotent: safe to re-run.
-- =====================================================================================================

-- Procedures/views/filtered indexes require these; set explicitly so the script is safe in sqlcmd/SSMS too.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.AppGPSUploadBatch', N'U') IS NULL
CREATE TABLE dbo.AppGPSUploadBatch
(
    BatchID           UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_AppGPSUploadBatch PRIMARY KEY NONCLUSTERED,
    RowNo             BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT UX_AppGPSUploadBatch_RowNo UNIQUE CLUSTERED,
    EmployeeID        INT              NOT NULL CONSTRAINT FK_AppGPSUploadBatch_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    DeviceID          UNIQUEIDENTIFIER NOT NULL CONSTRAINT FK_AppGPSUploadBatch_AppDeviceRegistration REFERENCES dbo.AppDeviceRegistration (DeviceID),
    ReceivedUtc       DATETIME2(3)     NOT NULL CONSTRAINT DF_AppGPSUploadBatch_ReceivedUtc DEFAULT (SYSUTCDATETIME()),
    LastReceivedUtc   DATETIME2(3)     NOT NULL CONSTRAINT DF_AppGPSUploadBatch_LastReceivedUtc DEFAULT (SYSUTCDATETIME()),
    DeviceClockUtc    DATETIME2(3)     NULL,
    ClockSkewSeconds  INT              NULL,       -- device clock minus server clock at receipt
    PointsReceived    INT              NOT NULL CONSTRAINT DF_AppGPSUploadBatch_PointsReceived DEFAULT (0),
    PointsInserted    INT              NOT NULL CONSTRAINT DF_AppGPSUploadBatch_PointsInserted DEFAULT (0),
    PointsDuplicate   INT              NOT NULL CONSTRAINT DF_AppGPSUploadBatch_PointsDuplicate DEFAULT (0),
    PointsRejected    INT              NOT NULL CONSTRAINT DF_AppGPSUploadBatch_PointsRejected DEFAULT (0),
    FirstCaptureUtc   DATETIME2(3)     NULL,
    LastCaptureUtc    DATETIME2(3)     NULL,
    RepeatCount       INT              NOT NULL CONSTRAINT DF_AppGPSUploadBatch_RepeatCount DEFAULT (0)  -- re-sends of the same BatchID
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppGPSUploadBatch_EmployeeID_ReceivedUtc' AND object_id = OBJECT_ID(N'dbo.AppGPSUploadBatch'))
    CREATE NONCLUSTERED INDEX IX_AppGPSUploadBatch_EmployeeID_ReceivedUtc ON dbo.AppGPSUploadBatch (EmployeeID, ReceivedUtc) INCLUDE (PointsReceived, PointsInserted, ClockSkewSeconds);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppGPSUploadBatch_DeviceID_ReceivedUtc' AND object_id = OBJECT_ID(N'dbo.AppGPSUploadBatch'))
    CREATE NONCLUSTERED INDEX IX_AppGPSUploadBatch_DeviceID_ReceivedUtc ON dbo.AppGPSUploadBatch (DeviceID, ReceivedUtc);
GO

-- ★ High volume. Clustered on GPSLogRowID (append-only identity); GPSEventID (device GUID) unique nonclustered.
-- DutySessionID / UploadBatchID deliberately have no FK: offline points may arrive before the duty-start record.
IF OBJECT_ID(N'dbo.AppEmployeeGPSLog', N'U') IS NULL
CREATE TABLE dbo.AppEmployeeGPSLog
(
    GPSLogRowID             BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppEmployeeGPSLog PRIMARY KEY CLUSTERED,
    GPSEventID              UNIQUEIDENTIFIER NOT NULL,
    EmployeeID              INT              NOT NULL CONSTRAINT FK_AppEmployeeGPSLog_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    DeviceID                UNIQUEIDENTIFIER NOT NULL CONSTRAINT FK_AppEmployeeGPSLog_AppDeviceRegistration REFERENCES dbo.AppDeviceRegistration (DeviceID),
    DutySessionID           UNIQUEIDENTIFIER NULL,
    EventType               TINYINT          NOT NULL,   -- TrackingEventType
    Latitude                DECIMAL(9,6)     NULL,
    Longitude               DECIMAL(9,6)     NULL,
    AccuracyMeters          DECIMAL(8,2)     NULL,
    Speed                   DECIMAL(8,2)     NULL,       -- metres/second
    Heading                 DECIMAL(8,2)     NULL,       -- degrees 0..360
    Altitude                DECIMAL(8,2)     NULL,       -- metres
    DeviceCaptureTimeUtc    DATETIME2(3)     NOT NULL,   -- device clock (original, never rewritten)
    FixTimeUtc              DATETIME2(3)     NULL,       -- location provider time
    ServerReceivedTimeUtc   DATETIME2(3)     NOT NULL CONSTRAINT DF_AppEmployeeGPSLog_ServerReceivedTimeUtc DEFAULT (SYSUTCDATETIME()),
    BatteryLevel            TINYINT          NULL,
    ChargingStatus          BIT              NULL,
    LocationProvider        VARCHAR(20)      NULL,       -- gps|network|fused
    MockLocationSignal      BIT              NOT NULL CONSTRAINT DF_AppEmployeeGPSLog_MockLocationSignal DEFAULT (0),
    SyncStatus              TINYINT          NOT NULL CONSTRAINT DF_AppEmployeeGPSLog_SyncStatus DEFAULT (3),  -- SyncStatus (3 ReceivedByServer)
    TrackingSettingsVersion BIGINT           NOT NULL CONSTRAINT DF_AppEmployeeGPSLog_TrackingSettingsVersion DEFAULT (0),
    UploadBatchID           UNIQUEIDENTIFIER NULL,
    CONSTRAINT CK_AppEmployeeGPSLog_EventType CHECK (EventType BETWEEN 1 AND 8),
    CONSTRAINT CK_AppEmployeeGPSLog_SyncStatus CHECK (SyncStatus BETWEEN 0 AND 8),
    CONSTRAINT CK_AppEmployeeGPSLog_LatLon CHECK ((Latitude IS NULL AND Longitude IS NULL) OR (Latitude BETWEEN -90 AND 90 AND Longitude BETWEEN -180 AND 180)),
    CONSTRAINT CK_AppEmployeeGPSLog_LocationHasCoordinates CHECK (EventType <> 1 OR Latitude IS NOT NULL),
    CONSTRAINT CK_AppEmployeeGPSLog_BatteryLevel CHECK (BatteryLevel IS NULL OR BatteryLevel <= 100)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppEmployeeGPSLog_GPSEventID' AND object_id = OBJECT_ID(N'dbo.AppEmployeeGPSLog'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_AppEmployeeGPSLog_GPSEventID ON dbo.AppEmployeeGPSLog (GPSEventID) INCLUDE (EmployeeID);
-- Route playback / gap report: covering index (no key lookups)
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppEmployeeGPSLog_EmployeeID_DeviceCaptureTimeUtc' AND object_id = OBJECT_ID(N'dbo.AppEmployeeGPSLog'))
    CREATE NONCLUSTERED INDEX IX_AppEmployeeGPSLog_EmployeeID_DeviceCaptureTimeUtc ON dbo.AppEmployeeGPSLog (EmployeeID, DeviceCaptureTimeUtc)
        INCLUDE (GPSEventID, EventType, Latitude, Longitude, AccuracyMeters, Speed, Heading, BatteryLevel, ChargingStatus, MockLocationSignal, DutySessionID);
GO

-- One row per employee. Updated only when a newer Location fix arrives (live map reads only this table).
IF OBJECT_ID(N'dbo.AppEmployeeLastLocation', N'U') IS NULL
CREATE TABLE dbo.AppEmployeeLastLocation
(
    EmployeeID            INT              NOT NULL CONSTRAINT PK_AppEmployeeLastLocation PRIMARY KEY
                                                    CONSTRAINT FK_AppEmployeeLastLocation_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    DeviceID              UNIQUEIDENTIFIER NULL,
    DutySessionID         UNIQUEIDENTIFIER NULL,
    GPSEventID            UNIQUEIDENTIFIER NULL,
    Latitude              DECIMAL(9,6)     NULL,
    Longitude             DECIMAL(9,6)     NULL,
    AccuracyMeters        DECIMAL(8,2)     NULL,
    Speed                 DECIMAL(8,2)     NULL,
    Heading               DECIMAL(8,2)     NULL,
    Altitude              DECIMAL(8,2)     NULL,
    DeviceCaptureTimeUtc  DATETIME2(3)     NULL,   -- capture time of the stored fix (comparison key for "newer")
    FixTimeUtc            DATETIME2(3)     NULL,
    ServerReceivedTimeUtc DATETIME2(3)     NULL,
    BatteryLevel          TINYINT          NULL,
    ChargingStatus        BIT              NULL,
    LocationProvider      VARCHAR(20)      NULL,
    MockLocationSignal    BIT              NOT NULL CONSTRAINT DF_AppEmployeeLastLocation_MockLocationSignal DEFAULT (0),
    LastEventType         TINYINT          NULL,   -- latest tracking event of any type (diagnostics included)
    LastEventUtc          DATETIME2(3)     NULL,
    LastServerContactUtc  DATETIME2(3)     NULL,   -- last GPS upload received from the employee
    UpdatedUtc            DATETIME2(3)     NOT NULL CONSTRAINT DF_AppEmployeeLastLocation_UpdatedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_AppEmployeeLastLocation_LatLon CHECK ((Latitude IS NULL AND Longitude IS NULL) OR (Latitude BETWEEN -90 AND 90 AND Longitude BETWEEN -180 AND 180))
);
GO

-- Derived geo events: GeofenceEnter|GeofenceExit|Stop|GpsGap|OutsideDutyWindow ...
IF OBJECT_ID(N'dbo.AppGeoEvent', N'U') IS NULL
CREATE TABLE dbo.AppGeoEvent
(
    GeoEventID          BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppGeoEvent PRIMARY KEY,
    EmployeeID          INT              NOT NULL CONSTRAINT FK_AppGeoEvent_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    DeviceID            UNIQUEIDENTIFIER NULL,
    DutySessionID       UNIQUEIDENTIFIER NULL,
    EventType           VARCHAR(30)      NOT NULL,
    ReportingLocationID INT              NULL CONSTRAINT FK_AppGeoEvent_AppReportingLocation REFERENCES dbo.AppReportingLocation (ReportingLocationID),
    PartyID             INT              NULL,
    Latitude            DECIMAL(9,6)     NULL,
    Longitude           DECIMAL(9,6)     NULL,
    StartedUtc          DATETIME2(3)     NOT NULL,
    EndedUtc            DATETIME2(3)     NULL,
    DurationSeconds     INT              NULL,
    Details             NVARCHAR(500)    NULL,
    CreatedUtc          DATETIME2(3)     NOT NULL CONSTRAINT DF_AppGeoEvent_CreatedUtc DEFAULT (SYSUTCDATETIME())
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppGeoEvent_EmployeeID_StartedUtc' AND object_id = OBJECT_ID(N'dbo.AppGeoEvent'))
    CREATE NONCLUSTERED INDEX IX_AppGeoEvent_EmployeeID_StartedUtc ON dbo.AppGeoEvent (EmployeeID, StartedUtc) INCLUDE (EventType, EndedUtc);
GO

-- TVP used by usp_AppEmployeeGPSLog_InsertBatch. Mirrors Orient.Contracts.GpsPointDto (doubles as FLOAT;
-- the procedure validates, clamps and converts to the DECIMAL storage types). EmployeeID/DeviceID come from proc params.
-- A type referenced by procedures cannot be altered: change it only via a new migration (drop procs, drop type, recreate).
IF TYPE_ID(N'dbo.GpsPointTableType') IS NULL
CREATE TYPE dbo.GpsPointTableType AS TABLE
(
    GPSEventID              UNIQUEIDENTIFIER NOT NULL,
    DutySessionID           UNIQUEIDENTIFIER NULL,
    EventType               TINYINT          NOT NULL,
    Latitude                FLOAT            NULL,
    Longitude               FLOAT            NULL,
    AccuracyMeters          FLOAT            NULL,
    SpeedMps                FLOAT            NULL,
    HeadingDegrees          FLOAT            NULL,
    AltitudeMeters          FLOAT            NULL,
    DeviceCaptureTimeUtc    DATETIME2(3)     NOT NULL,
    FixTimeUtc              DATETIME2(3)     NULL,
    BatteryPercent          SMALLINT         NULL,
    IsCharging              BIT              NULL,
    Provider                VARCHAR(20)      NULL,
    MockLocationSignal      BIT              NOT NULL,
    TrackingSettingsVersion BIGINT           NOT NULL
);
GO
