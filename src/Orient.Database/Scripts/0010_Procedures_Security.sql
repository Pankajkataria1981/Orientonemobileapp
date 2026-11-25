-- orient:reapply-on-change
-- =====================================================================================================
-- 0010_Procedures_Security.sql  —  Login audit, lockout, refresh-token issue/rotation/revocation
-- Error numbers 50300-50399.
-- =====================================================================================================

-- Procedures/views/filtered indexes require these; set explicitly so the script is safe in sqlcmd/SSMS too.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.usp_AppLoginAudit_Insert', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_AppLoginAudit_Insert;
GO
/* Records a login attempt that is not handled by RecordFailedLogin/RecordSuccessfulLogin
   (unknown employee code, inactive account, device revoked/pending/limit, locked account). No result set. */
CREATE PROCEDURE dbo.usp_AppLoginAudit_Insert
    @EmployeeCodeEntered NVARCHAR(30),
    @Channel             VARCHAR(10),
    @Result              TINYINT,
    @EmployeeID          INT              = NULL,
    @DeviceID            UNIQUEIDENTIFIER = NULL,
    @IpAddress           VARCHAR(45)      = NULL,
    @UserAgent           NVARCHAR(400)    = NULL,
    @AppVersion          NVARCHAR(30)     = NULL,
    @Details             NVARCHAR(500)    = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    INSERT dbo.AppLoginAudit (EmployeeID, EmployeeCodeEntered, DeviceID, Channel, Result, IpAddress, UserAgent, AppVersion, Details)
    VALUES (@EmployeeID, ISNULL(@EmployeeCodeEntered, N''), @DeviceID, @Channel, @Result, @IpAddress, @UserAgent, @AppVersion, @Details);
END;
GO

IF OBJECT_ID(N'dbo.usp_AppEmployee_RecordFailedLogin', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_AppEmployee_RecordFailedLogin;
GO
/* Wrong password for an existing employee. Increments FailedCount; when it reaches MaxFailedLogins (effective setting)
   the account is locked for LockoutMinutes. An expired lockout restarts the counter. Writes AppLoginAudit
   (Result 1 InvalidCredentials) and, on lock, AppSecurityEvent ACCOUNT_LOCKED.
   Result set (1 row): FailedCount INT, IsLockedOut BIT, LockoutEndUtc DATETIME2(3) NULL, MaxFailedLogins INT, RemainingAttempts INT */
CREATE PROCEDURE dbo.usp_AppEmployee_RecordFailedLogin
    @EmployeeID INT,
    @Channel    VARCHAR(10)      = 'mobile',
    @DeviceID   UNIQUEIDENTIFIER = NULL,
    @IpAddress  VARCHAR(45)      = NULL,
    @UserAgent  NVARCHAR(400)    = NULL,
    @AppVersion NVARCHAR(30)     = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @Max INT = dbo.ufn_AppSettings_GetInt('MaxFailedLogins', @EmployeeID, 5);
    DECLARE @LockMinutes INT = dbo.ufn_AppSettings_GetInt('LockoutMinutes', @EmployeeID, 30);
    DECLARE @Count INT, @LockEnd DATETIME2(3), @NewlyLocked BIT = 0, @Code NVARCHAR(30);
    DECLARE @OwnTran BIT = CASE WHEN @@TRANCOUNT = 0 THEN 1 ELSE 0 END;

    BEGIN TRY
        IF @OwnTran = 1 BEGIN TRANSACTION;

        SELECT @Count = c.FailedCount, @LockEnd = c.LockoutEndUtc, @Code = e.EmployeeCode
        FROM dbo.AppUserCredential AS c WITH (UPDLOCK, HOLDLOCK)
        JOIN dbo.AppEmployee AS e ON e.EmployeeID = c.EmployeeID
        WHERE c.EmployeeID = @EmployeeID;

        IF @Count IS NULL THROW 50300, N'usp_AppEmployee_RecordFailedLogin: no credential for this employee.', 1;

        IF @LockEnd IS NOT NULL AND @LockEnd <= @Now
            SELECT @Count = 0, @LockEnd = NULL;          -- lockout expired → start again

        SET @Count += 1;
        IF @LockEnd IS NULL AND @Max > 0 AND @Count >= @Max
            SELECT @LockEnd = DATEADD(MINUTE, @LockMinutes, @Now), @NewlyLocked = 1;

        UPDATE dbo.AppUserCredential
           SET FailedCount = @Count, LastFailedUtc = @Now, LockoutEndUtc = @LockEnd, UpdatedUtc = @Now
         WHERE EmployeeID = @EmployeeID;

        INSERT dbo.AppLoginAudit (EmployeeID, EmployeeCodeEntered, DeviceID, Channel, Result, AttemptUtc, IpAddress, UserAgent, AppVersion, Details)
        VALUES (@EmployeeID, @Code, @DeviceID, @Channel, 1, @Now, @IpAddress, @UserAgent, @AppVersion,
                CASE WHEN @NewlyLocked = 1 THEN N'Account locked after ' + CONVERT(NVARCHAR(10), @Count) + N' failed attempts' END);

        IF @NewlyLocked = 1
            INSERT dbo.AppSecurityEvent (EventType, Severity, EmployeeID, DeviceID, OccurredUtc, IpAddress, Details)
            VALUES ('ACCOUNT_LOCKED', 3, @EmployeeID, @DeviceID, @Now, @IpAddress,
                    N'Locked until ' + CONVERT(NVARCHAR(30), @LockEnd, 126) + N'Z after ' + CONVERT(NVARCHAR(10), @Count) + N' failed logins');

        IF @OwnTran = 1 COMMIT TRANSACTION;

        SELECT @Count AS FailedCount,
               CAST(CASE WHEN @LockEnd > @Now THEN 1 ELSE 0 END AS BIT) AS IsLockedOut,
               @LockEnd AS LockoutEndUtc, @Max AS MaxFailedLogins,
               CASE WHEN @Max <= 0 THEN NULL WHEN @Max - @Count < 0 THEN 0 ELSE @Max - @Count END AS RemainingAttempts;
    END TRY
    BEGIN CATCH
        IF @OwnTran = 1 AND XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END;
GO

IF OBJECT_ID(N'dbo.usp_AppEmployee_RecordSuccessfulLogin', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_AppEmployee_RecordSuccessfulLogin;
GO
/* Password verified. Clears FailedCount/lockout, sets LastLoginUtc (credential and device), writes AppLoginAudit.
   @Result = LoginResultCode to log (0 Success, 7 PasswordExpired, 8 MustChangePassword).
   Result set (1 row): MustChangePassword BIT, PasswordExpiresUtc DATETIME2(3) NULL, SecurityStamp UNIQUEIDENTIFIER, LastLoginUtc */
CREATE PROCEDURE dbo.usp_AppEmployee_RecordSuccessfulLogin
    @EmployeeID INT,
    @Channel    VARCHAR(10)      = 'mobile',
    @DeviceID   UNIQUEIDENTIFIER = NULL,
    @IpAddress  VARCHAR(45)      = NULL,
    @UserAgent  NVARCHAR(400)    = NULL,
    @AppVersion NVARCHAR(30)     = NULL,
    @Result     TINYINT          = 0
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME(), @Code NVARCHAR(30);
    DECLARE @OwnTran BIT = CASE WHEN @@TRANCOUNT = 0 THEN 1 ELSE 0 END;

    BEGIN TRY
        IF @OwnTran = 1 BEGIN TRANSACTION;

        UPDATE dbo.AppUserCredential
           SET FailedCount = 0, LockoutEndUtc = NULL, LastLoginUtc = @Now, UpdatedUtc = @Now
         WHERE EmployeeID = @EmployeeID;
        IF @@ROWCOUNT = 0 THROW 50310, N'usp_AppEmployee_RecordSuccessfulLogin: no credential for this employee.', 1;

        IF @DeviceID IS NOT NULL
            UPDATE dbo.AppDeviceRegistration
               SET LastLoginUtc = @Now, LastSeenUtc = @Now, AppVersion = ISNULL(@AppVersion, AppVersion), UpdatedUtc = @Now
             WHERE DeviceID = @DeviceID AND EmployeeID = @EmployeeID;

        SELECT @Code = EmployeeCode FROM dbo.AppEmployee WHERE EmployeeID = @EmployeeID;
        INSERT dbo.AppLoginAudit (EmployeeID, EmployeeCodeEntered, DeviceID, Channel, Result, AttemptUtc, IpAddress, UserAgent, AppVersion)
        VALUES (@EmployeeID, @Code, @DeviceID, @Channel, @Result, @Now, @IpAddress, @UserAgent, @AppVersion);

        IF @OwnTran = 1 COMMIT TRANSACTION;

        SELECT MustChangePassword, PasswordExpiresUtc, SecurityStamp, LastLoginUtc
        FROM dbo.AppUserCredential WHERE EmployeeID = @EmployeeID;
    END TRY
    BEGIN CATCH
        IF @OwnTran = 1 AND XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END;
GO

IF OBJECT_ID(N'dbo.usp_AppRefreshToken_Issue', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_AppRefreshToken_Issue;
GO
/* Stores a new refresh token (hash only) at login. New FamilyID/SessionID are generated when not supplied.
   Result set (1 row): RefreshTokenID BIGINT, FamilyID UNIQUEIDENTIFIER, SessionID UNIQUEIDENTIFIER, ExpiresUtc */
CREATE PROCEDURE dbo.usp_AppRefreshToken_Issue
    @EmployeeID INT,
    @TokenHash  CHAR(64),
    @ExpiresUtc DATETIME2(3),
    @DeviceID   UNIQUEIDENTIFIER = NULL,
    @FamilyID   UNIQUEIDENTIFIER = NULL,
    @SessionID  UNIQUEIDENTIFIER = NULL,
    @Client     VARCHAR(10)      = 'mobile',
    @IpAddress  VARCHAR(45)      = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF @ExpiresUtc <= SYSUTCDATETIME() THROW 50320, N'usp_AppRefreshToken_Issue: @ExpiresUtc must be in the future.', 1;
    SELECT @FamilyID = ISNULL(@FamilyID, NEWID()), @SessionID = ISNULL(@SessionID, NEWID());

    INSERT dbo.AppRefreshToken (TokenHash, FamilyID, SessionID, EmployeeID, DeviceID, Client, ExpiresUtc, CreatedByIp)
    VALUES (LOWER(@TokenHash), @FamilyID, @SessionID, @EmployeeID, @DeviceID, @Client, @ExpiresUtc, @IpAddress);

    SELECT CAST(SCOPE_IDENTITY() AS BIGINT) AS RefreshTokenID, @FamilyID AS FamilyID, @SessionID AS SessionID, @ExpiresUtc AS ExpiresUtc;
END;
GO

IF OBJECT_ID(N'dbo.usp_AppRefreshToken_Rotate', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_AppRefreshToken_Rotate;
GO
/* Atomically rotates a refresh token: revokes @OldHash (Rotated, ReplacedByTokenID) and stores @NewHash in the same family.
   Status codes (result column Status):
     0 Rotated            – success, use the new token
     1 NotFound           – unknown token
     2 Expired            – token expired (no family action)
     3 ReuseDetected      – @OldHash was already revoked/replaced → the WHOLE family is revoked (TOKEN_REUSE security event)
     4 DeviceMismatch     – token belongs to another device → family revoked
     5 EmployeeInactive   – employee deactivated → family revoked
     6 DeviceNotAllowed   – device Revoked/Blocked → family revoked
   Result set (1 row): Status TINYINT, StatusName VARCHAR(20), EmployeeID INT NULL, DeviceID UNIQUEIDENTIFIER NULL,
                       FamilyID UNIQUEIDENTIFIER NULL, SessionID UNIQUEIDENTIFIER NULL, NewRefreshTokenID BIGINT NULL, NewExpiresUtc DATETIME2(3) NULL */
CREATE PROCEDURE dbo.usp_AppRefreshToken_Rotate
    @OldHash       CHAR(64),
    @NewHash       CHAR(64),
    @NewExpiresUtc DATETIME2(3),
    @DeviceID      UNIQUEIDENTIFIER = NULL,
    @IpAddress     VARCHAR(45)      = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @TokenID BIGINT, @EmployeeID INT, @TokDevice UNIQUEIDENTIFIER, @FamilyID UNIQUEIDENTIFIER, @SessionID UNIQUEIDENTIFIER,
            @Client VARCHAR(10), @Expires DATETIME2(3), @Revoked DATETIME2(3), @Status TINYINT, @NewID BIGINT,
            @EmpActive BIT, @DevStatus TINYINT, @FamilyReason VARCHAR(30);
    DECLARE @OwnTran BIT = CASE WHEN @@TRANCOUNT = 0 THEN 1 ELSE 0 END;

    BEGIN TRY
        IF @OwnTran = 1 BEGIN TRANSACTION;

        SELECT @TokenID = t.RefreshTokenID, @EmployeeID = t.EmployeeID, @TokDevice = t.DeviceID, @FamilyID = t.FamilyID,
               @SessionID = t.SessionID, @Client = t.Client, @Expires = t.ExpiresUtc, @Revoked = t.RevokedUtc
        FROM dbo.AppRefreshToken AS t WITH (UPDLOCK, HOLDLOCK)
        WHERE t.TokenHash = LOWER(@OldHash);

        IF @TokenID IS NULL
            SET @Status = 1;
        ELSE
        BEGIN
            SELECT @EmpActive = IsActive FROM dbo.AppEmployee WHERE EmployeeID = @EmployeeID;
            IF @TokDevice IS NOT NULL SELECT @DevStatus = Status FROM dbo.AppDeviceRegistration WHERE DeviceID = @TokDevice;

            IF @Revoked IS NOT NULL                                       SELECT @Status = 3, @FamilyReason = 'ReuseDetected';
            ELSE IF @DeviceID IS NOT NULL AND (@TokDevice IS NULL OR @TokDevice <> @DeviceID)
                                                                          SELECT @Status = 4, @FamilyReason = 'DeviceMismatch';
            ELSE IF ISNULL(@EmpActive, 0) = 0                             SELECT @Status = 5, @FamilyReason = 'EmployeeInactive';
            ELSE IF @DevStatus IN (2, 3)                                  SELECT @Status = 6, @FamilyReason = 'DeviceRevoked';
            ELSE IF @Expires <= @Now                                      SET @Status = 2;
            ELSE                                                          SET @Status = 0;
        END

        IF @FamilyReason IS NOT NULL
        BEGIN
            UPDATE dbo.AppRefreshToken
               SET RevokedUtc = @Now, RevokedReason = @FamilyReason
             WHERE FamilyID = @FamilyID AND RevokedUtc IS NULL;

            INSERT dbo.AppSecurityEvent (EventType, Severity, EmployeeID, DeviceID, OccurredUtc, IpAddress, Details)
            VALUES (CASE @Status WHEN 3 THEN 'TOKEN_REUSE' WHEN 4 THEN 'TOKEN_DEVICE_MISMATCH' ELSE 'TOKEN_FAMILY_REVOKED' END,
                    CASE WHEN @Status IN (3, 4) THEN 3 ELSE 2 END, @EmployeeID, ISNULL(@DeviceID, @TokDevice), @Now, @IpAddress,
                    N'Refresh token family ' + CONVERT(NVARCHAR(36), @FamilyID) + N' revoked: ' + CAST(@FamilyReason AS NVARCHAR(30)));
        END
        ELSE IF @Status = 2
        BEGIN
            UPDATE dbo.AppRefreshToken SET RevokedUtc = @Now, RevokedReason = 'Expired' WHERE RefreshTokenID = @TokenID;
        END
        ELSE IF @Status = 0
        BEGIN
            IF @NewExpiresUtc <= @Now THROW 50330, N'usp_AppRefreshToken_Rotate: @NewExpiresUtc must be in the future.', 1;

            INSERT dbo.AppRefreshToken (TokenHash, FamilyID, SessionID, EmployeeID, DeviceID, Client, IssuedUtc, ExpiresUtc, CreatedByIp)
            VALUES (LOWER(@NewHash), @FamilyID, @SessionID, @EmployeeID, @TokDevice, @Client, @Now, @NewExpiresUtc, @IpAddress);
            SET @NewID = SCOPE_IDENTITY();

            UPDATE dbo.AppRefreshToken
               SET RevokedUtc = @Now, RevokedReason = 'Rotated', ReplacedByTokenID = @NewID, LastUsedUtc = @Now
             WHERE RefreshTokenID = @TokenID;

            IF @TokDevice IS NOT NULL
                UPDATE dbo.AppDeviceRegistration SET LastSeenUtc = @Now WHERE DeviceID = @TokDevice;
        END

        IF @OwnTran = 1 COMMIT TRANSACTION;

        SELECT @Status AS Status,
               CAST(CASE @Status WHEN 0 THEN 'Rotated' WHEN 1 THEN 'NotFound' WHEN 2 THEN 'Expired' WHEN 3 THEN 'ReuseDetected'
                                 WHEN 4 THEN 'DeviceMismatch' WHEN 5 THEN 'EmployeeInactive' WHEN 6 THEN 'DeviceNotAllowed' END AS VARCHAR(20)) AS StatusName,
               @EmployeeID AS EmployeeID, @TokDevice AS DeviceID, @FamilyID AS FamilyID, @SessionID AS SessionID,
               @NewID AS NewRefreshTokenID, CASE WHEN @Status = 0 THEN @NewExpiresUtc END AS NewExpiresUtc;
    END TRY
    BEGIN CATCH
        IF @OwnTran = 1 AND XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END;
GO

IF OBJECT_ID(N'dbo.usp_AppRefreshToken_Revoke', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_AppRefreshToken_Revoke;
GO
/* Logout: revokes one token (and by default its family). Result set (1 row): RowsRevoked INT */
CREATE PROCEDURE dbo.usp_AppRefreshToken_Revoke
    @TokenHash    CHAR(64),
    @Reason       VARCHAR(30) = 'Logout',
    @RevokeFamily BIT         = 1
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    DECLARE @FamilyID UNIQUEIDENTIFIER, @Rows INT = 0;
    SELECT @FamilyID = FamilyID FROM dbo.AppRefreshToken WHERE TokenHash = LOWER(@TokenHash);

    IF @FamilyID IS NOT NULL
    BEGIN
        UPDATE dbo.AppRefreshToken
           SET RevokedUtc = SYSUTCDATETIME(), RevokedReason = @Reason
         WHERE RevokedUtc IS NULL
           AND ((@RevokeFamily = 1 AND FamilyID = @FamilyID) OR TokenHash = LOWER(@TokenHash));
        SET @Rows = @@ROWCOUNT;
    END
    SELECT @Rows AS RowsRevoked;
END;
GO

IF OBJECT_ID(N'dbo.usp_AppRefreshToken_RevokeAll', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_AppRefreshToken_RevokeAll;
GO
/* Revokes all active tokens of an employee (optionally only one device): password change/reset, device revoke, deactivation.
   Result set (1 row): RowsRevoked INT */
CREATE PROCEDURE dbo.usp_AppRefreshToken_RevokeAll
    @EmployeeID INT,
    @DeviceID   UNIQUEIDENTIFIER = NULL,
    @Reason     VARCHAR(30)      = 'AdminRevoked'
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    UPDATE dbo.AppRefreshToken
       SET RevokedUtc = SYSUTCDATETIME(), RevokedReason = @Reason
     WHERE EmployeeID = @EmployeeID AND RevokedUtc IS NULL AND (@DeviceID IS NULL OR DeviceID = @DeviceID);
    SELECT @@ROWCOUNT AS RowsRevoked;
END;
GO
