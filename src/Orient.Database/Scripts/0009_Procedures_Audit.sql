-- orient:reapply-on-change
-- =====================================================================================================
-- 0009_Procedures_Audit.sql  —  Tamper-evident audit log (SHA-256 hash chain)
--
-- RowHash(n) = SHA256( PrevHash(n) || SHA256(fields) || SHA256*(OldValues) || SHA256*(NewValues) )
-- PrevHash(n) = RowHash(n-1); PrevHash of the first row = 32 zero bytes.
-- SHA256*(NVARCHAR(MAX)) = chunked hash: h0 = SHA256(DATALENGTH as 8 bytes); h(i) = SHA256(h(i-1) || bytes(chunk i)).
--   SQL Server 2014 HASHBYTES accepts at most 8000 input bytes, so chunks are 3984 characters
--   (32-byte running hash + 3984*2 = 7968 bytes = 8000 bytes total).
-- Writers are serialised with sp_getapplock (transaction-owned) so the chain never forks.
-- UPDATE/DELETE are blocked by an INSTEAD OF trigger (and DENY in 0016).
-- Error numbers 50200-50299.
-- =====================================================================================================

-- Procedures/views/filtered indexes require these; set explicitly so the script is safe in sqlcmd/SSMS too.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.ufn_Sha256_Long', N'FN') IS NOT NULL DROP FUNCTION dbo.ufn_Sha256_Long;
GO
CREATE FUNCTION dbo.ufn_Sha256_Long (@Value NVARCHAR(MAX))
RETURNS BINARY(32)
AS
BEGIN
    IF @Value IS NULL RETURN 0x0000000000000000000000000000000000000000000000000000000000000000;

    DECLARE @Chars BIGINT = DATALENGTH(@Value) / 2;
    DECLARE @Hash  VARBINARY(32) = HASHBYTES('SHA2_256', CAST(DATALENGTH(@Value) AS VARBINARY(8)));
    DECLARE @Pos   BIGINT = 1;
    DECLARE @Chunk NVARCHAR(3984);

    WHILE @Pos <= @Chars
    BEGIN
        SET @Chunk = SUBSTRING(@Value, @Pos, 3984);
        SET @Hash  = HASHBYTES('SHA2_256', @Hash + CAST(@Chunk AS VARBINARY(7968)));
        SET @Pos  += 3984;
    END

    RETURN @Hash;
END;
GO

IF OBJECT_ID(N'dbo.ufn_AppAuditLog_ComputeHash', N'FN') IS NOT NULL DROP FUNCTION dbo.ufn_AppAuditLog_ComputeHash;
GO
CREATE FUNCTION dbo.ufn_AppAuditLog_ComputeHash
(
    @PrevHash        BINARY(32),
    @OccurredUtc     DATETIME2(3),
    @ActorEmployeeID INT,
    @ActorType       VARCHAR(20),
    @Action          VARCHAR(100),
    @EntityType      VARCHAR(100),
    @EntityID        NVARCHAR(100),
    @OldValues       NVARCHAR(MAX),
    @NewValues       NVARCHAR(MAX),
    @IpAddress       VARCHAR(45),
    @CorrelationId   VARCHAR(100)
)
RETURNS BINARY(32)
AS
BEGIN
    DECLARE @Sep NCHAR(1) = NCHAR(31), @Null NCHAR(1) = NCHAR(30);
    -- Bounded (< 600 chars = < 1200 bytes) so a single HASHBYTES call is safe on SQL Server 2014.
    DECLARE @Fields NVARCHAR(1000) =
          CONVERT(NVARCHAR(30), @OccurredUtc, 126)                         + @Sep
        + ISNULL(CONVERT(NVARCHAR(11), @ActorEmployeeID), @Null)           + @Sep
        + ISNULL(CAST(@ActorType AS NVARCHAR(20)), @Null)                  + @Sep
        + ISNULL(CAST(@Action AS NVARCHAR(100)), @Null)                    + @Sep
        + ISNULL(CAST(@EntityType AS NVARCHAR(100)), @Null)                + @Sep
        + ISNULL(@EntityID, @Null)                                         + @Sep
        + ISNULL(CAST(@IpAddress AS NVARCHAR(45)), @Null)                  + @Sep
        + ISNULL(CAST(@CorrelationId AS NVARCHAR(100)), @Null);

    RETURN HASHBYTES('SHA2_256',
              @PrevHash
            + HASHBYTES('SHA2_256', @Fields)
            + dbo.ufn_Sha256_Long(@OldValues)
            + dbo.ufn_Sha256_Long(@NewValues));
END;
GO

IF OBJECT_ID(N'dbo.usp_AppAuditLog_Insert', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_AppAuditLog_Insert;
GO
/* Appends one audit row to the hash chain. Parameter names match Orient.Infrastructure.Core.SqlAuditWriter.
   May be called inside a caller transaction (audit-or-fail); the chain lock is then held until the caller commits.
   Result set (1 row): AuditID BIGINT, RowHash BINARY(32) */
CREATE PROCEDURE dbo.usp_AppAuditLog_Insert
    @ActorEmployeeId INT            = NULL,
    @ActorType       VARCHAR(20)    = 'Employee',
    @Action          VARCHAR(100),
    @EntityType      VARCHAR(100),
    @EntityId        NVARCHAR(100)  = NULL,
    @OldValues       NVARCHAR(MAX)  = NULL,
    @NewValues       NVARCHAR(MAX)  = NULL,
    @IpAddress       VARCHAR(45)    = NULL,
    @CorrelationId   VARCHAR(100)   = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @Action IS NULL OR @EntityType IS NULL THROW 50200, N'usp_AppAuditLog_Insert: @Action and @EntityType are required.', 1;
    SET @ActorType = ISNULL(@ActorType, 'System');

    DECLARE @OwnTran BIT = CASE WHEN @@TRANCOUNT = 0 THEN 1 ELSE 0 END;
    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @Prev BINARY(32), @RowHash BINARY(32), @AuditID BIGINT, @rc INT;

    BEGIN TRY
        IF @OwnTran = 1 BEGIN TRANSACTION;

        EXEC @rc = sys.sp_getapplock @Resource = N'dbo.AppAuditLog.HashChain', @LockMode = N'Exclusive',
                                     @LockOwner = N'Transaction', @LockTimeout = 30000;
        IF @rc < 0 THROW 50201, N'usp_AppAuditLog_Insert: could not acquire the audit chain lock.', 1;

        SELECT TOP (1) @Prev = RowHash FROM dbo.AppAuditLog WITH (UPDLOCK, HOLDLOCK) ORDER BY AuditID DESC;
        SET @Prev = ISNULL(@Prev, 0x0000000000000000000000000000000000000000000000000000000000000000);

        SET @RowHash = dbo.ufn_AppAuditLog_ComputeHash(@Prev, @Now, @ActorEmployeeId, @ActorType, @Action, @EntityType,
                                                       @EntityId, @OldValues, @NewValues, @IpAddress, @CorrelationId);

        INSERT dbo.AppAuditLog (OccurredUtc, ActorEmployeeID, ActorType, Action, EntityType, EntityID, OldValues, NewValues,
                                IpAddress, CorrelationId, PrevHash, RowHash)
        VALUES (@Now, @ActorEmployeeId, @ActorType, @Action, @EntityType, @EntityId, @OldValues, @NewValues,
                @IpAddress, @CorrelationId, @Prev, @RowHash);
        SET @AuditID = SCOPE_IDENTITY();

        IF @OwnTran = 1 COMMIT TRANSACTION;
        SELECT @AuditID AS AuditID, @RowHash AS RowHash;
    END TRY
    BEGIN CATCH
        IF @OwnTran = 1 AND XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END;
GO

IF OBJECT_ID(N'dbo.usp_AppAuditLog_VerifyChain', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_AppAuditLog_VerifyChain;
GO
/* Verifies the hash chain between @FromAuditID and @ToAuditID (NULL = start / end).
   Result set (always 1 row): IsValid BIT, RowsChecked BIGINT, FirstBrokenAuditID BIGINT NULL,
   Problem VARCHAR(30) NULL ('PrevHashMismatch' = a row was deleted/inserted/reordered before it,
   'RowHashMismatch' = the row content was modified), FromAuditID, ToAuditID, HeadRowHash BINARY(32). */
CREATE PROCEDURE dbo.usp_AppAuditLog_VerifyChain
    @FromAuditID BIGINT = NULL,
    @ToAuditID   BIGINT = NULL
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Genesis BINARY(32) = 0x0000000000000000000000000000000000000000000000000000000000000000;
    DECLARE @ExpectedFirstPrev BINARY(32), @Rows BIGINT, @BrokenID BIGINT, @Problem VARCHAR(30), @Head BINARY(32);

    IF @FromAuditID IS NULL SELECT @FromAuditID = MIN(AuditID) FROM dbo.AppAuditLog;
    IF @ToAuditID   IS NULL SELECT @ToAuditID   = MAX(AuditID) FROM dbo.AppAuditLog;

    SELECT TOP (1) @ExpectedFirstPrev = RowHash FROM dbo.AppAuditLog WHERE AuditID < @FromAuditID ORDER BY AuditID DESC;
    SET @ExpectedFirstPrev = ISNULL(@ExpectedFirstPrev, @Genesis);

    ;WITH r AS
    (
        SELECT a.AuditID, a.PrevHash, a.RowHash,
               LAG(a.RowHash, 1, @ExpectedFirstPrev) OVER (ORDER BY a.AuditID) AS ExpectedPrev,
               dbo.ufn_AppAuditLog_ComputeHash(a.PrevHash, a.OccurredUtc, a.ActorEmployeeID, a.ActorType, a.Action, a.EntityType,
                                               a.EntityID, a.OldValues, a.NewValues, a.IpAddress, a.CorrelationId) AS Recomputed
        FROM dbo.AppAuditLog AS a
        WHERE a.AuditID BETWEEN @FromAuditID AND @ToAuditID
    )
    SELECT TOP (1) @BrokenID = r.AuditID,
                   @Problem  = CASE WHEN r.PrevHash <> r.ExpectedPrev THEN 'PrevHashMismatch' ELSE 'RowHashMismatch' END
    FROM r
    WHERE r.PrevHash <> r.ExpectedPrev OR r.RowHash <> r.Recomputed
    ORDER BY r.AuditID;

    SELECT @Rows = COUNT_BIG(*) FROM dbo.AppAuditLog WHERE AuditID BETWEEN @FromAuditID AND @ToAuditID;
    SELECT TOP (1) @Head = RowHash FROM dbo.AppAuditLog ORDER BY AuditID DESC;

    SELECT CAST(CASE WHEN @BrokenID IS NULL THEN 1 ELSE 0 END AS BIT) AS IsValid,
           ISNULL(@Rows, 0) AS RowsChecked, @BrokenID AS FirstBrokenAuditID, @Problem AS Problem,
           @FromAuditID AS FromAuditID, @ToAuditID AS ToAuditID, @Head AS HeadRowHash;
END;
GO

IF OBJECT_ID(N'dbo.usp_AppAuditLog_GetHead', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_AppAuditLog_GetHead;
GO
/* Returns the chain head for external anchoring (e.g. daily e-mail / log of the head hash, which detects tail truncation).
   Result set (0/1 row): AuditID BIGINT, OccurredUtc DATETIME2(3), RowHashHex CHAR(64) */
CREATE PROCEDURE dbo.usp_AppAuditLog_GetHead
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP (1) AuditID, OccurredUtc, LOWER(CONVERT(CHAR(64), RowHash, 2)) AS RowHashHex
    FROM dbo.AppAuditLog ORDER BY AuditID DESC;
END;
GO

IF OBJECT_ID(N'dbo.TR_AppAuditLog_BlockModify', N'TR') IS NOT NULL DROP TRIGGER dbo.TR_AppAuditLog_BlockModify;
GO
CREATE TRIGGER dbo.TR_AppAuditLog_BlockModify ON dbo.AppAuditLog
INSTEAD OF UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    THROW 50210, N'AppAuditLog is append-only: UPDATE and DELETE are not permitted (tamper-evident hash chain).', 1;
END;
GO
