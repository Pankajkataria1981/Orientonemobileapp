-- orient:reapply-on-change
-- =====================================================================================================
-- 0030_PhotoOffload.sql  —  Photo offload to an office archive agent (Option B).
--
-- Lifecycle, tracked on AppEvidence.ArchiveState (distinct from RetentionStatus so the two never collide):
--   0 OnServer           normal; file is on this server's evidence disk
--   1 ArchivedConfirmed  the office agent has pulled the file and RE-VERIFIED its StoredSha256
--   2 Offloaded          the file has been deleted from THIS server; the office archive holds the only copy
--   3 RestoreRequested   an admin asked (in the portal) to see an offloaded photo; the agent should push it back
--   4 Restored           the agent re-uploaded the file; it is on this server again and viewable
--
-- Hard safety rule enforced in SQL: a file is NEVER offloaded unless ArchiveState = 1 (office confirmed a
-- checksum-matched copy). The server cannot delete a photo the office has not verifiably received.
-- Offload also skips legal holds, rows the 365-day retention has touched, and photos of transactions that
-- are still open / under review / have an open alert.
-- Error numbers 50700-50799.
-- =====================================================================================================

SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- ---------------------------------------------------------------- Columns (idempotent)
IF COL_LENGTH('dbo.AppEvidence', 'ArchiveState') IS NULL
    ALTER TABLE dbo.AppEvidence ADD ArchiveState TINYINT NOT NULL CONSTRAINT DF_AppEvidence_ArchiveState DEFAULT (0);
GO
IF COL_LENGTH('dbo.AppEvidence', 'ArchiveConfirmedUtc') IS NULL
    ALTER TABLE dbo.AppEvidence ADD ArchiveConfirmedUtc DATETIME2(3) NULL;
GO
IF COL_LENGTH('dbo.AppEvidence', 'ArchiveAgentId') IS NULL
    ALTER TABLE dbo.AppEvidence ADD ArchiveAgentId NVARCHAR(100) NULL;
GO
IF COL_LENGTH('dbo.AppEvidence', 'OffloadedUtc') IS NULL
    ALTER TABLE dbo.AppEvidence ADD OffloadedUtc DATETIME2(3) NULL;
GO
IF COL_LENGTH('dbo.AppEvidence', 'RestoreRequestedUtc') IS NULL
    ALTER TABLE dbo.AppEvidence ADD RestoreRequestedUtc DATETIME2(3) NULL;
GO
IF COL_LENGTH('dbo.AppEvidence', 'RestoredUtc') IS NULL
    ALTER TABLE dbo.AppEvidence ADD RestoredUtc DATETIME2(3) NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_AppEvidence_ArchiveState' AND parent_object_id = OBJECT_ID(N'dbo.AppEvidence'))
    ALTER TABLE dbo.AppEvidence ADD CONSTRAINT CK_AppEvidence_ArchiveState CHECK (ArchiveState BETWEEN 0 AND 4);
GO

-- Pending-archive and offload-eligible scans are driven off ArchiveState; keyset-paged by RowNo.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppEvidence_ArchiveState' AND object_id = OBJECT_ID(N'dbo.AppEvidence'))
    CREATE NONCLUSTERED INDEX IX_AppEvidence_ArchiveState ON dbo.AppEvidence (ArchiveState, RowNo)
        INCLUDE (StoragePath, StoredSha256, CapturedUtc, OwnerType, OwnerID, RetentionStatus);
GO

-- ---------------------------------------------------------------- usp_Archive_ListForArchive
IF OBJECT_ID(N'dbo.usp_Archive_ListForArchive', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Archive_ListForArchive;
GO
/* Files on this server that the office agent has not yet confirmed. Keyset paging: pass the last RowNo seen
   (0 to start). Result set: EvidenceID, RowNo, StoragePath, StoredSha256, StoredSizeBytes, ContentType, Kind, CapturedUtc */
CREATE PROCEDURE dbo.usp_Archive_ListForArchive
    @AfterRowNo BIGINT = 0,
    @Take       INT    = 500
AS
BEGIN
    SET NOCOUNT ON;
    IF @Take IS NULL OR @Take NOT BETWEEN 1 AND 5000 SET @Take = 500;
    IF @AfterRowNo IS NULL SET @AfterRowNo = 0;
    SELECT TOP (@Take)
           ev.EvidenceID, ev.RowNo, ev.StoragePath, ev.StoredSha256 AS Sha256, ev.StoredSizeBytes AS SizeBytes, ev.ContentType, ev.Kind, ev.CapturedUtc
    FROM dbo.AppEvidence AS ev
    WHERE ev.ArchiveState = 0
      AND ev.RetentionStatus = 0
      AND ev.RowNo > @AfterRowNo
      AND ev.ReceivedUtc IS NOT NULL
      AND ev.StoragePath IS NOT NULL
      AND ev.StoredSha256 IS NOT NULL
    ORDER BY ev.RowNo;
END;
GO

-- ---------------------------------------------------------------- usp_Archive_ConfirmArchived
IF OBJECT_ID(N'dbo.usp_Archive_ConfirmArchived', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Archive_ConfirmArchived;
GO
/* The agent calls this AFTER it has stored the file and recomputed its SHA-256. The confirmation is accepted
   only when the supplied checksum matches StoredSha256 (a mismatch is rejected, never confirmed).
   Result set (1 row): Accepted BIT, Reason NVARCHAR(100) */
CREATE PROCEDURE dbo.usp_Archive_ConfirmArchived
    @EvidenceID UNIQUEIDENTIFIER,
    @Sha256     CHAR(64),
    @AgentId    NVARCHAR(100) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @state TINYINT, @stored CHAR(64);
    SELECT @state = ArchiveState, @stored = StoredSha256 FROM dbo.AppEvidence WHERE EvidenceID = @EvidenceID;

    IF @state IS NULL      BEGIN SELECT CAST(0 AS BIT) AS Accepted, N'Unknown evidence' AS Reason; RETURN; END
    IF @stored IS NULL     BEGIN SELECT CAST(0 AS BIT) AS Accepted, N'No stored file' AS Reason; RETURN; END
    IF @Sha256 IS NULL OR UPPER(@Sha256) <> UPPER(@stored)
                           BEGIN SELECT CAST(0 AS BIT) AS Accepted, N'Checksum mismatch' AS Reason; RETURN; END
    -- Idempotent: already confirmed/offloaded is treated as success.
    IF @state IN (1, 2)    BEGIN SELECT CAST(1 AS BIT) AS Accepted, N'Already archived' AS Reason; RETURN; END
    IF @state <> 0         BEGIN SELECT CAST(0 AS BIT) AS Accepted, N'Not archivable in current state' AS Reason; RETURN; END

    UPDATE dbo.AppEvidence
       SET ArchiveState = 1, ArchiveConfirmedUtc = SYSUTCDATETIME(), ArchiveAgentId = @AgentId
     WHERE EvidenceID = @EvidenceID AND ArchiveState = 0;
    SELECT CAST(1 AS BIT) AS Accepted, N'Confirmed' AS Reason;
END;
GO

-- ---------------------------------------------------------------- usp_Archive_ListForOffload
IF OBJECT_ID(N'dbo.usp_Archive_ListForOffload', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Archive_ListForOffload;
GO
/* Files that may now be deleted from THIS server: office-confirmed (ArchiveState 1), older than the offload age,
   and whose owner transaction is closed and un-alerted. @AfterDays NULL = PhotoOffloadAfterDays setting.
   The worker deletes each file and then calls usp_Archive_MarkOffloaded.
   Result set: EvidenceID, StoragePath, StoredSha256, Kind, CapturedUtc   (then 1 summary row: RowsEligible INT) */
CREATE PROCEDURE dbo.usp_Archive_ListForOffload
    @AfterDays INT = NULL,
    @MaxRows   INT = 1000
AS
BEGIN
    SET NOCOUNT ON;
    IF @MaxRows IS NULL OR @MaxRows NOT BETWEEN 1 AND 100000 SET @MaxRows = 1000;

    -- Master switch: nothing is ever offloaded unless an administrator has turned PhotoOffloadEnabled on.
    IF LOWER(LTRIM(RTRIM(ISNULL(dbo.ufn_AppSettings_GetEffective('PhotoOffloadEnabled', NULL), 'false')))) <> 'true'
    BEGIN
        SELECT TOP (0) CAST(NULL AS UNIQUEIDENTIFIER) AS EvidenceID, CAST(NULL AS NVARCHAR(400)) AS StoragePath,
                       CAST(NULL AS CHAR(64)) AS StoredSha256, CAST(NULL AS TINYINT) AS Kind, CAST(NULL AS DATETIME2(3)) AS CapturedUtc;
        SELECT 0 AS RowsEligible;
        RETURN;
    END

    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    IF @AfterDays IS NULL SET @AfterDays = dbo.ufn_AppSettings_GetInt('PhotoOffloadAfterDays', 30, 3650);
    IF @AfterDays < 1 SET @AfterDays = 1;           -- never offload something captured in the future / today by misconfig
    DECLARE @Cutoff DATETIME2(3) = DATEADD(DAY, -@AfterDays, @Now);

    SELECT TOP (@MaxRows) ev.EvidenceID, ev.StoragePath, ev.StoredSha256, ev.Kind, ev.CapturedUtc
    FROM dbo.AppEvidence AS ev
    WHERE ev.ArchiveState = 1                       -- HARD GUARD: only office-confirmed copies
      AND ev.OffloadedUtc IS NULL
      AND ev.RetentionStatus = 0                    -- not marked/deleted/legal-hold by the 365-day retention
      AND ev.StoragePath IS NOT NULL
      AND ev.CapturedUtc < @Cutoff
      AND (   (ev.OwnerType = 1 AND EXISTS (SELECT 1 FROM dbo.AppAttendance AS a WHERE a.AttendanceID = ev.OwnerID
                                               AND a.VerificationStatus IN (2, 4)))
           OR (ev.OwnerType = 2 AND EXISTS (SELECT 1 FROM dbo.AppDutySession AS d WHERE d.DutySessionID = ev.OwnerID
                                               AND d.Status <> 1 AND d.VerificationStatus IN (2, 4)))
           OR (ev.OwnerType = 3 AND EXISTS (SELECT 1 FROM dbo.AppVisitMaster AS v WHERE v.VisitID = ev.OwnerID
                                               AND v.Status NOT IN (1, 2) AND v.VerificationStatus IN (2, 4)))
           OR (ev.OwnerType = 4 AND EXISTS (SELECT 1 FROM dbo.AppFuelTransaction AS f WHERE f.FuelTransactionID = ev.OwnerID
                                               AND f.VerificationStatus IN (2, 4))
                                AND NOT EXISTS (SELECT 1 FROM dbo.AppFuelFraudAlert AS fa WHERE fa.FuelTransactionID = ev.OwnerID AND fa.Status IN (1, 2))))
      AND NOT EXISTS (SELECT 1 FROM dbo.AppAlert AS al
                      WHERE al.ReferenceType = ev.OwnerType AND al.ReferenceID = ev.OwnerID AND al.Status IN (1, 2))
    ORDER BY ev.CapturedUtc;

    SELECT @@ROWCOUNT AS RowsEligible;
END;
GO

-- ---------------------------------------------------------------- usp_Archive_MarkOffloaded
IF OBJECT_ID(N'dbo.usp_Archive_MarkOffloaded', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Archive_MarkOffloaded;
GO
/* Called by the worker after the file was deleted from THIS server. StoragePath is kept (needed to restore the
   file to the same relative location). Only an office-confirmed row can move to Offloaded.
   Result set (1 row): RowsAffected INT */
CREATE PROCEDURE dbo.usp_Archive_MarkOffloaded
    @EvidenceID UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    UPDATE dbo.AppEvidence
       SET ArchiveState = 2, OffloadedUtc = SYSUTCDATETIME()
     WHERE EvidenceID = @EvidenceID AND ArchiveState = 1;
    SELECT @@ROWCOUNT AS RowsAffected;
END;
GO

-- ---------------------------------------------------------------- usp_Archive_RequestRestore
IF OBJECT_ID(N'dbo.usp_Archive_RequestRestore', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Archive_RequestRestore;
GO
/* Portal action: an admin wants to view an offloaded photo. Flags it so the agent re-uploads it.
   Result set (1 row): RowsAffected INT */
CREATE PROCEDURE dbo.usp_Archive_RequestRestore
    @EvidenceID UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    UPDATE dbo.AppEvidence
       SET ArchiveState = 3, RestoreRequestedUtc = SYSUTCDATETIME()
     WHERE EvidenceID = @EvidenceID AND ArchiveState = 2;
    SELECT @@ROWCOUNT AS RowsAffected;
END;
GO

-- ---------------------------------------------------------------- usp_Archive_ListRestoreRequests
IF OBJECT_ID(N'dbo.usp_Archive_ListRestoreRequests', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Archive_ListRestoreRequests;
GO
/* Files the agent must push back. Result set: EvidenceID, StoragePath, StoredSha256, ContentType, RestoreRequestedUtc */
CREATE PROCEDURE dbo.usp_Archive_ListRestoreRequests
    @Take INT = 200
AS
BEGIN
    SET NOCOUNT ON;
    IF @Take IS NULL OR @Take NOT BETWEEN 1 AND 5000 SET @Take = 200;
    SELECT TOP (@Take) ev.EvidenceID, ev.StoragePath, ev.StoredSha256 AS Sha256, ev.ContentType, ev.RestoreRequestedUtc
    FROM dbo.AppEvidence AS ev
    WHERE ev.ArchiveState = 3
    ORDER BY ev.RestoreRequestedUtc;
END;
GO

-- ---------------------------------------------------------------- usp_Archive_ConfirmRestored
IF OBJECT_ID(N'dbo.usp_Archive_ConfirmRestored', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Archive_ConfirmRestored;
GO
/* The API calls this after it has written the re-uploaded file back to the evidence store and verified its SHA-256.
   Result set (1 row): Accepted BIT, Reason NVARCHAR(100) */
CREATE PROCEDURE dbo.usp_Archive_ConfirmRestored
    @EvidenceID UNIQUEIDENTIFIER,
    @Sha256     CHAR(64)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @state TINYINT, @stored CHAR(64);
    SELECT @state = ArchiveState, @stored = StoredSha256 FROM dbo.AppEvidence WHERE EvidenceID = @EvidenceID;

    IF @state IS NULL  BEGIN SELECT CAST(0 AS BIT) AS Accepted, N'Unknown evidence' AS Reason; RETURN; END
    IF @Sha256 IS NULL OR UPPER(@Sha256) <> UPPER(@stored)
                       BEGIN SELECT CAST(0 AS BIT) AS Accepted, N'Checksum mismatch' AS Reason; RETURN; END
    IF @state = 4      BEGIN SELECT CAST(1 AS BIT) AS Accepted, N'Already restored' AS Reason; RETURN; END
    IF @state <> 3     BEGIN SELECT CAST(0 AS BIT) AS Accepted, N'Not awaiting restore' AS Reason; RETURN; END

    UPDATE dbo.AppEvidence
       SET ArchiveState = 4, RestoredUtc = SYSUTCDATETIME()
     WHERE EvidenceID = @EvidenceID AND ArchiveState = 3;
    SELECT CAST(1 AS BIT) AS Accepted, N'Restored' AS Reason;
END;
GO

-- ---------------------------------------------------------------- usp_Archive_Status
IF OBJECT_ID(N'dbo.usp_Archive_Status', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_Archive_Status;
GO
/* Portal dashboard. Result set (1 row):
   OnServer, ArchivedConfirmed, Offloaded, RestoreRequested, Restored, LastAgentContactUtc, OffloadedBytes */
CREATE PROCEDURE dbo.usp_Archive_Status
AS
BEGIN
    SET NOCOUNT ON;
    SELECT
        SUM(CASE WHEN ArchiveState = 0 THEN 1 ELSE 0 END) AS OnServer,
        SUM(CASE WHEN ArchiveState = 1 THEN 1 ELSE 0 END) AS ArchivedConfirmed,
        SUM(CASE WHEN ArchiveState = 2 THEN 1 ELSE 0 END) AS Offloaded,
        SUM(CASE WHEN ArchiveState = 3 THEN 1 ELSE 0 END) AS RestoreRequested,
        SUM(CASE WHEN ArchiveState = 4 THEN 1 ELSE 0 END) AS Restored,
        MAX(ArchiveConfirmedUtc)                          AS LastAgentContactUtc,
        SUM(CASE WHEN ArchiveState = 2 THEN ISNULL(StoredSizeBytes, 0) ELSE 0 END) AS OffloadedBytes
    FROM dbo.AppEvidence;
END;
GO
