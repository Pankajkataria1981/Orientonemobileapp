-- orient:reapply-on-change
-- =====================================================================================================
-- 0011_Procedures_Tracking.sql  —  Idempotent GPS batch ingestion
-- Error numbers 50400-50499.
-- =====================================================================================================

-- Procedures/views/filtered indexes require these; set explicitly so the script is safe in sqlcmd/SSMS too.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.usp_AppEmployeeGPSLog_InsertBatch', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_AppEmployeeGPSLog_InsertBatch;
GO
/* Inserts a GPS batch (GpsBatchRequest) idempotently.
   - Duplicates inside the batch (same GPSEventID) are collapsed; already-stored GPSEventIDs are skipped (WHERE NOT EXISTS).
   - Invalid points are rejected (not stored): lat/lon out of range or only one of them, EventType not 1..8,
     Location event without coordinates, GPSEventID already stored for ANOTHER employee.
     Out-of-range optional measures are cleaned (set NULL / clamped), never invented.
   - AppGPSUploadBatch is recorded once per @BatchID (re-sends increment RepeatCount).
   - AppEmployeeLastLocation is updated ONLY if the newest inserted Location point (capture time not more than
     5 minutes in the future) is newer than the stored one: late, older points never overwrite a newer last location.
   - AppDutySession.PointsReceived / FirstPointUtc / LastPointUtc / LastPointReceivedUtc are maintained.
   Result sets:
     1) (1 row) BatchID, Received INT, Inserted INT, Duplicates INT, Rejected INT, ServerReceivedUtc DATETIME2(3), ClockSkewSeconds INT NULL
     2) AcceptedIds: GPSEventID  — every TVP id now stored for this employee (inserted now or earlier)
     3) RejectedIds: GPSEventID, Reason VARCHAR(40) */
CREATE PROCEDURE dbo.usp_AppEmployeeGPSLog_InsertBatch
    @EmployeeID     INT,
    @DeviceID       UNIQUEIDENTIFIER,
    @BatchID        UNIQUEIDENTIFIER,
    @DeviceClockUtc DATETIME2(3) = NULL,
    @Points         dbo.GpsPointTableType READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @FutureLimit DATETIME2(3) = DATEADD(MINUTE, 5, @Now);
    DECLARE @Skew INT = CASE WHEN @DeviceClockUtc IS NULL THEN NULL ELSE DATEDIFF(SECOND, @Now, @DeviceClockUtc) END;
    DECLARE @Received INT, @Inserted INT = 0, @Rejected INT, @BatchEmployee INT;

    IF NOT EXISTS (SELECT 1 FROM dbo.AppDeviceRegistration WHERE DeviceID = @DeviceID AND EmployeeID = @EmployeeID)
        THROW 50400, N'usp_AppEmployeeGPSLog_InsertBatch: device is not registered to this employee.', 1;

    SELECT @Received = COUNT(*) FROM @Points;

    -- ---------- Stage, dedupe and validate (outside the transaction)
    CREATE TABLE #P
    (
        GPSEventID UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
        DutySessionID UNIQUEIDENTIFIER NULL, EventType TINYINT NOT NULL,
        Latitude DECIMAL(9,6) NULL, Longitude DECIMAL(9,6) NULL, AccuracyMeters DECIMAL(8,2) NULL, Speed DECIMAL(8,2) NULL,
        Heading DECIMAL(8,2) NULL, Altitude DECIMAL(8,2) NULL, DeviceCaptureTimeUtc DATETIME2(3) NOT NULL, FixTimeUtc DATETIME2(3) NULL,
        BatteryLevel TINYINT NULL, ChargingStatus BIT NULL, LocationProvider VARCHAR(20) NULL, MockLocationSignal BIT NOT NULL,
        TrackingSettingsVersion BIGINT NOT NULL, RejectReason VARCHAR(40) NULL
    );
    CREATE TABLE #Inserted (GPSEventID UNIQUEIDENTIFIER NOT NULL PRIMARY KEY);

    ;WITH d AS
    (
        SELECT p.*, ROW_NUMBER() OVER (PARTITION BY p.GPSEventID ORDER BY p.DeviceCaptureTimeUtc) AS rn
        FROM @Points AS p
    )
    INSERT #P (GPSEventID, DutySessionID, EventType, Latitude, Longitude, AccuracyMeters, Speed, Heading, Altitude,
               DeviceCaptureTimeUtc, FixTimeUtc, BatteryLevel, ChargingStatus, LocationProvider, MockLocationSignal,
               TrackingSettingsVersion, RejectReason)
    SELECT d.GPSEventID, d.DutySessionID, d.EventType,
           CASE WHEN v.CoordsOk = 1 THEN CAST(ROUND(d.Latitude, 6) AS DECIMAL(9,6)) END,
           CASE WHEN v.CoordsOk = 1 THEN CAST(ROUND(d.Longitude, 6) AS DECIMAL(9,6)) END,
           CASE WHEN d.AccuracyMeters IS NULL OR d.AccuracyMeters < 0 THEN NULL
                WHEN d.AccuracyMeters > 999999.99 THEN 999999.99 ELSE CAST(ROUND(d.AccuracyMeters, 2) AS DECIMAL(8,2)) END,
           CASE WHEN d.SpeedMps IS NULL OR d.SpeedMps < 0 OR d.SpeedMps > 999999.99 THEN NULL ELSE CAST(ROUND(d.SpeedMps, 2) AS DECIMAL(8,2)) END,
           CASE WHEN d.HeadingDegrees IS NULL OR d.HeadingDegrees < 0 OR d.HeadingDegrees > 360 THEN NULL ELSE CAST(ROUND(d.HeadingDegrees, 2) AS DECIMAL(8,2)) END,
           CASE WHEN d.AltitudeMeters IS NULL OR d.AltitudeMeters < -99999.99 OR d.AltitudeMeters > 999999.99 THEN NULL ELSE CAST(ROUND(d.AltitudeMeters, 2) AS DECIMAL(8,2)) END,
           d.DeviceCaptureTimeUtc, d.FixTimeUtc,
           CASE WHEN d.BatteryPercent BETWEEN 0 AND 100 THEN CAST(d.BatteryPercent AS TINYINT) END,
           d.IsCharging, LEFT(LOWER(d.Provider), 20), ISNULL(d.MockLocationSignal, 0), ISNULL(d.TrackingSettingsVersion, 0),
           CASE WHEN d.EventType NOT BETWEEN 1 AND 8 THEN 'INVALID_EVENT_TYPE'
                WHEN (d.Latitude IS NULL AND d.Longitude IS NOT NULL) OR (d.Latitude IS NOT NULL AND d.Longitude IS NULL) THEN 'INCOMPLETE_COORDINATES'
                WHEN d.Latitude IS NOT NULL AND v.CoordsOk = 0 THEN 'COORDINATES_OUT_OF_RANGE'
                WHEN d.EventType = 1 AND d.Latitude IS NULL THEN 'LOCATION_WITHOUT_COORDINATES'
           END
    FROM d
    CROSS APPLY (SELECT CASE WHEN d.Latitude BETWEEN -90 AND 90 AND d.Longitude BETWEEN -180 AND 180 THEN 1 ELSE 0 END AS CoordsOk) AS v
    WHERE d.rn = 1;

    -- Ids stored for a different employee are rejected (never silently "accepted").
    UPDATE p SET RejectReason = 'EVENT_ID_BELONGS_TO_OTHER_EMPLOYEE'
    FROM #P AS p
    JOIN dbo.AppEmployeeGPSLog AS g ON g.GPSEventID = p.GPSEventID
    WHERE g.EmployeeID <> @EmployeeID AND p.RejectReason IS NULL;

    DECLARE @FirstCapture DATETIME2(3), @LastCapture DATETIME2(3);
    SELECT @FirstCapture = MIN(DeviceCaptureTimeUtc), @LastCapture = MAX(DeviceCaptureTimeUtc) FROM #P WHERE RejectReason IS NULL;
    SELECT @Rejected = COUNT(*) FROM #P WHERE RejectReason IS NOT NULL;

    -- ---------- Short write transaction
    BEGIN TRY
        BEGIN TRANSACTION;

        SELECT @BatchEmployee = EmployeeID FROM dbo.AppGPSUploadBatch WITH (UPDLOCK, HOLDLOCK) WHERE BatchID = @BatchID;
        IF @BatchEmployee IS NOT NULL AND @BatchEmployee <> @EmployeeID
            THROW 50401, N'usp_AppEmployeeGPSLog_InsertBatch: @BatchID already used by another employee.', 1;

        IF @BatchEmployee IS NULL
            INSERT dbo.AppGPSUploadBatch (BatchID, EmployeeID, DeviceID, ReceivedUtc, LastReceivedUtc, DeviceClockUtc, ClockSkewSeconds,
                                          PointsReceived, FirstCaptureUtc, LastCaptureUtc)
            VALUES (@BatchID, @EmployeeID, @DeviceID, @Now, @Now, @DeviceClockUtc, @Skew, @Received, @FirstCapture, @LastCapture);

        INSERT dbo.AppEmployeeGPSLog (GPSEventID, EmployeeID, DeviceID, DutySessionID, EventType, Latitude, Longitude, AccuracyMeters,
                                      Speed, Heading, Altitude, DeviceCaptureTimeUtc, FixTimeUtc, ServerReceivedTimeUtc, BatteryLevel,
                                      ChargingStatus, LocationProvider, MockLocationSignal, SyncStatus, TrackingSettingsVersion, UploadBatchID)
        OUTPUT inserted.GPSEventID INTO #Inserted (GPSEventID)
        SELECT p.GPSEventID, @EmployeeID, @DeviceID, p.DutySessionID, p.EventType, p.Latitude, p.Longitude, p.AccuracyMeters,
               p.Speed, p.Heading, p.Altitude, p.DeviceCaptureTimeUtc, p.FixTimeUtc, @Now, p.BatteryLevel,
               p.ChargingStatus, p.LocationProvider, p.MockLocationSignal, 3, p.TrackingSettingsVersion, @BatchID
        FROM #P AS p
        WHERE p.RejectReason IS NULL
          AND NOT EXISTS (SELECT 1 FROM dbo.AppEmployeeGPSLog AS g WITH (UPDLOCK, HOLDLOCK) WHERE g.GPSEventID = p.GPSEventID)
        ORDER BY p.DeviceCaptureTimeUtc;
        SET @Inserted = @@ROWCOUNT;

        UPDATE dbo.AppGPSUploadBatch
           SET LastReceivedUtc = @Now,
               RepeatCount     = RepeatCount + CASE WHEN @BatchEmployee IS NULL THEN 0 ELSE 1 END,
               PointsInserted  = PointsInserted + @Inserted,
               PointsDuplicate = @Received - (PointsInserted + @Inserted) - @Rejected,
               PointsRejected  = @Rejected,
               DeviceClockUtc  = ISNULL(@DeviceClockUtc, DeviceClockUtc),
               ClockSkewSeconds = ISNULL(@Skew, ClockSkewSeconds)
         WHERE BatchID = @BatchID;

        -- Last location: newest INSERTED Location fix; only if newer than the stored one.
        DECLARE @L TABLE (GPSEventID UNIQUEIDENTIFIER, DutySessionID UNIQUEIDENTIFIER, Latitude DECIMAL(9,6), Longitude DECIMAL(9,6),
                          AccuracyMeters DECIMAL(8,2), Speed DECIMAL(8,2), Heading DECIMAL(8,2), Altitude DECIMAL(8,2),
                          DeviceCaptureTimeUtc DATETIME2(3), FixTimeUtc DATETIME2(3), BatteryLevel TINYINT, ChargingStatus BIT,
                          LocationProvider VARCHAR(20), MockLocationSignal BIT);
        INSERT @L
        SELECT TOP (1) p.GPSEventID, p.DutySessionID, p.Latitude, p.Longitude, p.AccuracyMeters, p.Speed, p.Heading, p.Altitude,
                       p.DeviceCaptureTimeUtc, p.FixTimeUtc, p.BatteryLevel, p.ChargingStatus, p.LocationProvider, p.MockLocationSignal
        FROM #P AS p
        JOIN #Inserted AS i ON i.GPSEventID = p.GPSEventID
        WHERE p.EventType = 1 AND p.Latitude IS NOT NULL AND p.DeviceCaptureTimeUtc <= @FutureLimit
        ORDER BY p.DeviceCaptureTimeUtc DESC;

        DECLARE @LastEventType TINYINT, @LastEventUtc DATETIME2(3);
        SELECT TOP (1) @LastEventType = p.EventType, @LastEventUtc = p.DeviceCaptureTimeUtc
        FROM #P AS p JOIN #Inserted AS i ON i.GPSEventID = p.GPSEventID
        WHERE p.DeviceCaptureTimeUtc <= @FutureLimit
        ORDER BY p.DeviceCaptureTimeUtc DESC;

        IF NOT EXISTS (SELECT 1 FROM dbo.AppEmployeeLastLocation WITH (UPDLOCK, HOLDLOCK) WHERE EmployeeID = @EmployeeID)
            INSERT dbo.AppEmployeeLastLocation (EmployeeID, DeviceID, LastServerContactUtc, UpdatedUtc) VALUES (@EmployeeID, @DeviceID, @Now, @Now);

        UPDATE ll
           SET DeviceID = @DeviceID, DutySessionID = l.DutySessionID, GPSEventID = l.GPSEventID, Latitude = l.Latitude, Longitude = l.Longitude,
               AccuracyMeters = l.AccuracyMeters, Speed = l.Speed, Heading = l.Heading, Altitude = l.Altitude,
               DeviceCaptureTimeUtc = l.DeviceCaptureTimeUtc, FixTimeUtc = l.FixTimeUtc, ServerReceivedTimeUtc = @Now,
               BatteryLevel = l.BatteryLevel, ChargingStatus = l.ChargingStatus, LocationProvider = l.LocationProvider,
               MockLocationSignal = l.MockLocationSignal, UpdatedUtc = @Now
        FROM dbo.AppEmployeeLastLocation AS ll
        CROSS JOIN @L AS l
        WHERE ll.EmployeeID = @EmployeeID
          AND (ll.DeviceCaptureTimeUtc IS NULL OR ll.DeviceCaptureTimeUtc < l.DeviceCaptureTimeUtc);

        UPDATE dbo.AppEmployeeLastLocation
           SET LastServerContactUtc = @Now,
               LastEventType = CASE WHEN @LastEventUtc IS NOT NULL AND (LastEventUtc IS NULL OR LastEventUtc < @LastEventUtc) THEN @LastEventType ELSE LastEventType END,
               LastEventUtc  = CASE WHEN @LastEventUtc IS NOT NULL AND (LastEventUtc IS NULL OR LastEventUtc < @LastEventUtc) THEN @LastEventUtc ELSE LastEventUtc END
         WHERE EmployeeID = @EmployeeID;

        -- Duty session statistics (only sessions of this employee)
        UPDATE s
           SET PointsReceived       = s.PointsReceived + x.Cnt,
               FirstPointUtc        = CASE WHEN s.FirstPointUtc IS NULL OR x.MinCapture < s.FirstPointUtc THEN x.MinCapture ELSE s.FirstPointUtc END,
               LastPointUtc         = CASE WHEN s.LastPointUtc  IS NULL OR x.MaxCapture > s.LastPointUtc  THEN x.MaxCapture ELSE s.LastPointUtc END,
               LastPointReceivedUtc = @Now,
               UpdatedUtc           = @Now
        FROM dbo.AppDutySession AS s
        JOIN (SELECT p.DutySessionID, COUNT(*) AS Cnt, MIN(p.DeviceCaptureTimeUtc) AS MinCapture, MAX(p.DeviceCaptureTimeUtc) AS MaxCapture
              FROM #P AS p JOIN #Inserted AS i ON i.GPSEventID = p.GPSEventID
              WHERE p.DutySessionID IS NOT NULL
              GROUP BY p.DutySessionID) AS x ON x.DutySessionID = s.DutySessionID
        WHERE s.EmployeeID = @EmployeeID;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH

    -- ---------- Results
    SELECT @BatchID AS BatchID, @Received AS Received, @Inserted AS Inserted,
           @Received - @Inserted - @Rejected AS Duplicates, @Rejected AS Rejected,
           @Now AS ServerReceivedUtc, @Skew AS ClockSkewSeconds;

    SELECT p.GPSEventID
    FROM #P AS p
    WHERE p.RejectReason IS NULL
      AND EXISTS (SELECT 1 FROM dbo.AppEmployeeGPSLog AS g WHERE g.GPSEventID = p.GPSEventID AND g.EmployeeID = @EmployeeID);

    SELECT p.GPSEventID, p.RejectReason AS Reason
    FROM #P AS p
    WHERE p.RejectReason IS NOT NULL;
END;
GO
