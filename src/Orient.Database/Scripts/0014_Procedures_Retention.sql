-- orient:reapply-on-change
-- =====================================================================================================
-- 0014_Procedures_Retention.sql  —  Batched archival / purge. Each run is logged in AppRetentionRun.
-- These procedures commit per batch and therefore refuse to run inside a caller transaction.
-- Transaction tables (attendance / visit / fuel) and their evidence are kept >= 365 days (enforced here).
-- Error numbers 50600-50699.
-- =====================================================================================================

-- Procedures/views/filtered indexes require these; set explicitly so the script is safe in sqlcmd/SSMS too.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.usp_Retention_ArchiveGps', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Retention_ArchiveGps;
GO
/* Moves AppEmployeeGPSLog rows with DeviceCaptureTimeUtc < @CutoffUtc into archive.AppEmployeeGPSLogArchive,
   @BatchSize rows per transaction (DELETE ... OUTPUT INTO = atomic move). @CutoffUtc NULL = now - GPSDataRetentionDays.
   Refuses a cutoff newer than now - GPSDataRetentionDays.
   Result set (1 row): RetentionRunID, RowsMoved BIGINT, Batches INT, CutoffUtc */
CREATE PROCEDURE dbo.usp_Retention_ArchiveGps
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
    DECLARE @Days INT = dbo.ufn_AppSettings_GetInt('GPSDataRetentionDays', NULL, 180);
    DECLARE @Limit DATETIME2(3) = DATEADD(DAY, -@Days, @Now);
    DECLARE @RunID BIGINT, @Rows INT, @Total BIGINT = 0, @Batches INT = 0, @Msg NVARCHAR(2000);
    SET @CutoffUtc = ISNULL(@CutoffUtc, @Limit);

    INSERT dbo.AppRetentionRun (JobName, CutoffUtc, BatchSize) VALUES ('ArchiveGps', @CutoffUtc, @BatchSize);
    SET @RunID = SCOPE_IDENTITY();

    IF @CutoffUtc > @Limit
    BEGIN
        SET @Msg = N'Refused: cutoff is newer than GPSDataRetentionDays (' + CONVERT(NVARCHAR(10), @Days) + N' days).';
        UPDATE dbo.AppRetentionRun SET Status = 'Refused', FinishedUtc = SYSUTCDATETIME(), Message = @Msg WHERE RetentionRunID = @RunID;
        THROW 50602, @Msg, 1;
    END

    BEGIN TRY
        WHILE 1 = 1
        BEGIN
            BEGIN TRANSACTION;
            DELETE TOP (@BatchSize) g
            OUTPUT deleted.GPSLogRowID, deleted.GPSEventID, deleted.EmployeeID, deleted.DeviceID, deleted.DutySessionID, deleted.EventType,
                   deleted.Latitude, deleted.Longitude, deleted.AccuracyMeters, deleted.Speed, deleted.Heading, deleted.Altitude,
                   deleted.DeviceCaptureTimeUtc, deleted.FixTimeUtc, deleted.ServerReceivedTimeUtc, deleted.BatteryLevel, deleted.ChargingStatus,
                   deleted.LocationProvider, deleted.MockLocationSignal, deleted.SyncStatus, deleted.TrackingSettingsVersion, deleted.UploadBatchID, @Now
            INTO archive.AppEmployeeGPSLogArchive (GPSLogRowID, GPSEventID, EmployeeID, DeviceID, DutySessionID, EventType,
                   Latitude, Longitude, AccuracyMeters, Speed, Heading, Altitude, DeviceCaptureTimeUtc, FixTimeUtc, ServerReceivedTimeUtc,
                   BatteryLevel, ChargingStatus, LocationProvider, MockLocationSignal, SyncStatus, TrackingSettingsVersion, UploadBatchID, ArchivedUtc)
            FROM dbo.AppEmployeeGPSLog AS g
            WHERE g.DeviceCaptureTimeUtc < @CutoffUtc;
            SET @Rows = @@ROWCOUNT;
            COMMIT TRANSACTION;

            SELECT @Total += @Rows, @Batches += 1;
            UPDATE dbo.AppRetentionRun SET RowsAffected = @Total, BatchesRun = @Batches WHERE RetentionRunID = @RunID;
            IF @Rows < @BatchSize OR (@MaxBatches IS NOT NULL AND @Batches >= @MaxBatches) BREAK;
        END

        UPDATE dbo.AppRetentionRun SET Status = 'Succeeded', FinishedUtc = SYSUTCDATETIME() WHERE RetentionRunID = @RunID;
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

IF OBJECT_ID(N'dbo.usp_Retention_PurgeGpsArchive', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Retention_PurgeGpsArchive;
GO
/* Permanently deletes archived GPS rows with DeviceCaptureTimeUtc < @CutoffUtc (NULL = now - RouteHistoryRetentionDays).
   Refuses a cutoff newer than now - RouteHistoryRetentionDays.
   Result set (1 row): RetentionRunID, RowsDeleted BIGINT, Batches INT, CutoffUtc */
CREATE PROCEDURE dbo.usp_Retention_PurgeGpsArchive
    @CutoffUtc  DATETIME2(3) = NULL,
    @BatchSize  INT          = 10000,
    @MaxBatches INT          = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF @@TRANCOUNT > 0 THROW 50600, N'Retention procedures must not run inside a transaction.', 1;
    IF @BatchSize IS NULL OR @BatchSize NOT BETWEEN 100 AND 100000 THROW 50601, N'@BatchSize must be between 100 and 100000.', 1;

    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @Days INT = dbo.ufn_AppSettings_GetInt('RouteHistoryRetentionDays', NULL, 365);
    DECLARE @Limit DATETIME2(3) = DATEADD(DAY, -@Days, @Now);
    DECLARE @RunID BIGINT, @Rows INT, @Total BIGINT = 0, @Batches INT = 0, @Msg NVARCHAR(2000);
    SET @CutoffUtc = ISNULL(@CutoffUtc, @Limit);

    INSERT dbo.AppRetentionRun (JobName, CutoffUtc, BatchSize) VALUES ('PurgeGpsArchive', @CutoffUtc, @BatchSize);
    SET @RunID = SCOPE_IDENTITY();

    IF @CutoffUtc > @Limit
    BEGIN
        SET @Msg = N'Refused: cutoff is newer than RouteHistoryRetentionDays (' + CONVERT(NVARCHAR(10), @Days) + N' days).';
        UPDATE dbo.AppRetentionRun SET Status = 'Refused', FinishedUtc = SYSUTCDATETIME(), Message = @Msg WHERE RetentionRunID = @RunID;
        THROW 50603, @Msg, 1;
    END

    BEGIN TRY
        WHILE 1 = 1
        BEGIN
            DELETE TOP (@BatchSize) FROM archive.AppEmployeeGPSLogArchive WHERE DeviceCaptureTimeUtc < @CutoffUtc;
            SET @Rows = @@ROWCOUNT;
            SELECT @Total += @Rows, @Batches += 1;
            IF @Rows < @BatchSize OR (@MaxBatches IS NOT NULL AND @Batches >= @MaxBatches) BREAK;
        END
        UPDATE dbo.AppRetentionRun SET Status = 'Succeeded', FinishedUtc = SYSUTCDATETIME(), RowsAffected = @Total, BatchesRun = @Batches
         WHERE RetentionRunID = @RunID;
        SELECT @RunID AS RetentionRunID, @Total AS RowsDeleted, @Batches AS Batches, @CutoffUtc AS CutoffUtc;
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

IF OBJECT_ID(N'dbo.usp_Retention_MarkEvidenceForDeletion', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Retention_MarkEvidenceForDeletion;
GO
/* Marks evidence files for deletion (RetentionStatus 0 → 1) and returns their storage paths; the worker deletes each file
   and then calls usp_Retention_ConfirmEvidenceDeleted. Metadata + hashes are kept (reuse detection, audit).
   Eligible only when ALL hold:
     - evidence CapturedUtc < @CutoffUtc (NULL = now - PhotoRetentionDays); refused if the cutoff is newer than now - 365 days;
     - the owner transaction exists, is older than TransactionRetentionDays (never < 365) and is closed:
       VerificationStatus Verified(2) or Rejected(4) (never Received/UnderVerification/Flagged), visit not Pending/InProgress,
       duty session not Active;
     - no open/acknowledged AppAlert references the owner, and (fuel) no open/acknowledged AppFuelFraudAlert;
     - not on legal hold (RetentionStatus 3) and a file is actually stored.
   Result set: EvidenceID, StoragePath, OwnerType, OwnerID, Kind, CapturedUtc  (then 1 summary row: RetentionRunID, RowsMarked) */
CREATE PROCEDURE dbo.usp_Retention_MarkEvidenceForDeletion
    @CutoffUtc DATETIME2(3) = NULL,
    @MaxRows   INT          = 1000
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF @@TRANCOUNT > 0 THROW 50600, N'Retention procedures must not run inside a transaction.', 1;
    IF @MaxRows IS NULL OR @MaxRows NOT BETWEEN 1 AND 100000 THROW 50604, N'@MaxRows must be between 1 and 100000.', 1;

    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @PhotoDays INT = dbo.ufn_AppSettings_GetInt('PhotoRetentionDays', NULL, 400);
    DECLARE @TxDays INT = dbo.ufn_AppSettings_GetInt('TransactionRetentionDays', NULL, 400);
    IF @TxDays < 365 SET @TxDays = 365;
    DECLARE @HardLimit DATETIME2(3) = DATEADD(DAY, -365, @Now);
    DECLARE @TxCutoff DATETIME2(3) = DATEADD(DAY, -@TxDays, @Now);
    DECLARE @RunID BIGINT, @Rows INT, @Msg NVARCHAR(2000);
    SET @CutoffUtc = ISNULL(@CutoffUtc, DATEADD(DAY, -@PhotoDays, @Now));

    INSERT dbo.AppRetentionRun (JobName, CutoffUtc, BatchSize) VALUES ('MarkEvidenceForDeletion', @CutoffUtc, @MaxRows);
    SET @RunID = SCOPE_IDENTITY();

    IF @CutoffUtc > @HardLimit
    BEGIN
        SET @Msg = N'Refused: evidence of transactions must be kept at least 365 days (cutoff too recent).';
        UPDATE dbo.AppRetentionRun SET Status = 'Refused', FinishedUtc = SYSUTCDATETIME(), Message = @Msg WHERE RetentionRunID = @RunID;
        THROW 50605, @Msg, 1;
    END

    DECLARE @Marked TABLE (EvidenceID UNIQUEIDENTIFIER, StoragePath NVARCHAR(400), OwnerType TINYINT, OwnerID UNIQUEIDENTIFIER,
                           Kind TINYINT, CapturedUtc DATETIME2(3));
    BEGIN TRY
        BEGIN TRANSACTION;
        UPDATE TOP (@MaxRows) ev
           SET RetentionStatus = 1, MarkedForDeletionUtc = @Now
        OUTPUT inserted.EvidenceID, inserted.StoragePath, inserted.OwnerType, inserted.OwnerID, inserted.Kind, inserted.CapturedUtc
        INTO @Marked (EvidenceID, StoragePath, OwnerType, OwnerID, Kind, CapturedUtc)
        FROM dbo.AppEvidence AS ev
        WHERE ev.RetentionStatus = 0
          AND ev.StoragePath IS NOT NULL
          AND ev.CapturedUtc < @CutoffUtc
          AND (   (ev.OwnerType = 1 AND EXISTS (SELECT 1 FROM dbo.AppAttendance AS a WHERE a.AttendanceID = ev.OwnerID
                                                   AND a.DeviceCaptureTimeUtc < @TxCutoff AND a.VerificationStatus IN (2, 4)))
               OR (ev.OwnerType = 2 AND EXISTS (SELECT 1 FROM dbo.AppDutySession AS d WHERE d.DutySessionID = ev.OwnerID
                                                   AND d.DeviceStartTimeUtc < @TxCutoff AND d.Status <> 1 AND d.VerificationStatus IN (2, 4)))
               OR (ev.OwnerType = 3 AND EXISTS (SELECT 1 FROM dbo.AppVisitMaster AS v WHERE v.VisitID = ev.OwnerID
                                                   AND v.DeviceCreatedUtc < @TxCutoff AND v.Status NOT IN (1, 2) AND v.VerificationStatus IN (2, 4)))
               OR (ev.OwnerType = 4 AND EXISTS (SELECT 1 FROM dbo.AppFuelTransaction AS f WHERE f.FuelTransactionID = ev.OwnerID
                                                   AND f.DeviceCaptureTimeUtc < @TxCutoff AND f.VerificationStatus IN (2, 4))
                                    AND NOT EXISTS (SELECT 1 FROM dbo.AppFuelFraudAlert AS fa WHERE fa.FuelTransactionID = ev.OwnerID AND fa.Status IN (1, 2))))
          AND NOT EXISTS (SELECT 1 FROM dbo.AppAlert AS al
                          WHERE al.ReferenceType = ev.OwnerType AND al.ReferenceID = ev.OwnerID AND al.Status IN (1, 2));
        SET @Rows = @@ROWCOUNT;
        COMMIT TRANSACTION;

        UPDATE dbo.AppRetentionRun SET Status = 'Succeeded', FinishedUtc = SYSUTCDATETIME(), RowsAffected = @Rows, BatchesRun = 1
         WHERE RetentionRunID = @RunID;

        SELECT EvidenceID, StoragePath, OwnerType, OwnerID, Kind, CapturedUtc FROM @Marked;
        SELECT @RunID AS RetentionRunID, @Rows AS RowsMarked;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        SET @Msg = LEFT(ERROR_MESSAGE(), 2000);
        UPDATE dbo.AppRetentionRun SET Status = 'Failed', FinishedUtc = SYSUTCDATETIME(), Message = @Msg WHERE RetentionRunID = @RunID;
        THROW;
    END CATCH
END;
GO

IF OBJECT_ID(N'dbo.usp_Retention_ConfirmEvidenceDeleted', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Retention_ConfirmEvidenceDeleted;
GO
/* Called by the worker after the file was deleted from the evidence store. Result set (1 row): RowsAffected INT */
CREATE PROCEDURE dbo.usp_Retention_ConfirmEvidenceDeleted
    @EvidenceID UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    UPDATE dbo.AppEvidence
       SET RetentionStatus = 2, FileDeletedUtc = SYSUTCDATETIME(), StoragePath = NULL
     WHERE EvidenceID = @EvidenceID AND RetentionStatus = 1;
    SELECT @@ROWCOUNT AS RowsAffected;
END;
GO

IF OBJECT_ID(N'dbo.usp_Retention_PurgeExpiredTokens', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Retention_PurgeExpiredTokens;
GO
/* Deletes refresh tokens that expired more than @OlderThanDays days ago (reuse detection for those is moot: they are expired).
   Result set (1 row): RetentionRunID, RowsDeleted BIGINT */
CREATE PROCEDURE dbo.usp_Retention_PurgeExpiredTokens
    @OlderThanDays INT = 30,
    @BatchSize     INT = 5000
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF @@TRANCOUNT > 0 THROW 50600, N'Retention procedures must not run inside a transaction.', 1;
    IF @OlderThanDays IS NULL OR @OlderThanDays < 1 THROW 50606, N'@OlderThanDays must be >= 1.', 1;
    IF @BatchSize IS NULL OR @BatchSize NOT BETWEEN 100 AND 100000 THROW 50601, N'@BatchSize must be between 100 and 100000.', 1;

    DECLARE @Cutoff DATETIME2(3) = DATEADD(DAY, -@OlderThanDays, SYSUTCDATETIME());
    DECLARE @RunID BIGINT, @Rows INT, @Total BIGINT = 0, @Batches INT = 0, @Msg NVARCHAR(2000);

    INSERT dbo.AppRetentionRun (JobName, CutoffUtc, BatchSize) VALUES ('PurgeExpiredTokens', @Cutoff, @BatchSize);
    SET @RunID = SCOPE_IDENTITY();

    BEGIN TRY
        WHILE 1 = 1
        BEGIN
            BEGIN TRANSACTION;
            DECLARE @Victims TABLE (RefreshTokenID BIGINT PRIMARY KEY);
            DELETE FROM @Victims;
            INSERT @Victims (RefreshTokenID)
            SELECT TOP (@BatchSize) RefreshTokenID FROM dbo.AppRefreshToken WHERE ExpiresUtc < @Cutoff ORDER BY RefreshTokenID;

            -- break the self-reference (rotation chain) before deleting
            UPDATE t SET ReplacedByTokenID = NULL
            FROM dbo.AppRefreshToken AS t JOIN @Victims AS v ON v.RefreshTokenID = t.ReplacedByTokenID;

            DELETE t FROM dbo.AppRefreshToken AS t JOIN @Victims AS v ON v.RefreshTokenID = t.RefreshTokenID;
            SET @Rows = @@ROWCOUNT;
            COMMIT TRANSACTION;

            SELECT @Total += @Rows, @Batches += 1;
            IF @Rows < @BatchSize BREAK;
        END
        UPDATE dbo.AppRetentionRun SET Status = 'Succeeded', FinishedUtc = SYSUTCDATETIME(), RowsAffected = @Total, BatchesRun = @Batches
         WHERE RetentionRunID = @RunID;
        SELECT @RunID AS RetentionRunID, @Total AS RowsDeleted;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        SET @Msg = LEFT(ERROR_MESSAGE(), 2000);
        UPDATE dbo.AppRetentionRun SET Status = 'Failed', FinishedUtc = SYSUTCDATETIME(), Message = @Msg, RowsAffected = @Total WHERE RetentionRunID = @RunID;
        THROW;
    END CATCH
END;
GO

IF OBJECT_ID(N'dbo.usp_Retention_PurgeOperationalLogs', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Retention_PurgeOperationalLogs;
GO
/* Purges high-churn operational rows older than @CutoffUtc (NULL = now - 180 days; refused if newer than now - 90 days):
   AppSyncAudit, AppGPSUploadBatch, read/expired AppNotification, sent/abandoned AppEmailOutbox.
   Security/audit tables (AppAuditLog, AppLoginAudit, AppSecurityEvent, AppDataAccessLog) are NOT touched.
   Result set (1 row): RetentionRunID, RowsDeleted BIGINT */
CREATE PROCEDURE dbo.usp_Retention_PurgeOperationalLogs
    @CutoffUtc DATETIME2(3) = NULL,
    @BatchSize INT          = 10000
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF @@TRANCOUNT > 0 THROW 50600, N'Retention procedures must not run inside a transaction.', 1;
    IF @BatchSize IS NULL OR @BatchSize NOT BETWEEN 100 AND 100000 THROW 50601, N'@BatchSize must be between 100 and 100000.', 1;

    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @RunID BIGINT, @Rows INT, @Total BIGINT = 0, @Batches INT = 0, @Msg NVARCHAR(2000);
    SET @CutoffUtc = ISNULL(@CutoffUtc, DATEADD(DAY, -180, @Now));

    INSERT dbo.AppRetentionRun (JobName, CutoffUtc, BatchSize) VALUES ('PurgeOperationalLogs', @CutoffUtc, @BatchSize);
    SET @RunID = SCOPE_IDENTITY();

    IF @CutoffUtc > DATEADD(DAY, -90, @Now)
    BEGIN
        SET @Msg = N'Refused: operational logs are kept at least 90 days.';
        UPDATE dbo.AppRetentionRun SET Status = 'Refused', FinishedUtc = SYSUTCDATETIME(), Message = @Msg WHERE RetentionRunID = @RunID;
        THROW 50607, @Msg, 1;
    END

    BEGIN TRY
        SET @Rows = 1;
        WHILE @Rows > 0
        BEGIN
            DELETE TOP (@BatchSize) FROM dbo.AppSyncAudit WHERE ServerReceivedUtc < @CutoffUtc;
            SET @Rows = @@ROWCOUNT; SELECT @Total += @Rows, @Batches += 1;
        END
        SET @Rows = 1;
        WHILE @Rows > 0
        BEGIN
            DELETE TOP (@BatchSize) FROM dbo.AppGPSUploadBatch WHERE LastReceivedUtc < @CutoffUtc;
            SET @Rows = @@ROWCOUNT; SELECT @Total += @Rows, @Batches += 1;
        END
        SET @Rows = 1;
        WHILE @Rows > 0
        BEGIN
            DELETE TOP (@BatchSize) FROM dbo.AppNotification
             WHERE CreatedUtc < @CutoffUtc AND (IsRead = 1 OR (ExpiresUtc IS NOT NULL AND ExpiresUtc < @Now));
            SET @Rows = @@ROWCOUNT; SELECT @Total += @Rows, @Batches += 1;
        END
        SET @Rows = 1;
        WHILE @Rows > 0
        BEGIN
            DELETE TOP (@BatchSize) FROM dbo.AppEmailOutbox WHERE CreatedUtc < @CutoffUtc AND Status IN (2, 4);
            SET @Rows = @@ROWCOUNT; SELECT @Total += @Rows, @Batches += 1;
        END

        UPDATE dbo.AppRetentionRun SET Status = 'Succeeded', FinishedUtc = SYSUTCDATETIME(), RowsAffected = @Total, BatchesRun = @Batches
         WHERE RetentionRunID = @RunID;
        SELECT @RunID AS RetentionRunID, @Total AS RowsDeleted;
    END TRY
    BEGIN CATCH
        IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        SET @Msg = LEFT(ERROR_MESSAGE(), 2000);
        UPDATE dbo.AppRetentionRun SET Status = 'Failed', FinishedUtc = SYSUTCDATETIME(), Message = @Msg, RowsAffected = @Total WHERE RetentionRunID = @RunID;
        THROW;
    END CATCH
END;
GO
