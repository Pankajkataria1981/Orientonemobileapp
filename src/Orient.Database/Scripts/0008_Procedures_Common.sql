-- orient:reapply-on-change
-- =====================================================================================================
-- 0008_Procedures_Common.sql  —  Alerts (dedup), activity timeline, settings maintenance
-- Pattern: SET NOCOUNT/XACT_ABORT ON; own transaction only when the caller has none; TRY/CATCH + THROW.
-- Error numbers 50100-50199.
-- =====================================================================================================

-- Procedures/views/filtered indexes require these; set explicitly so the script is safe in sqlcmd/SSMS too.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.usp_AppAlert_Raise', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_AppAlert_Raise;
GO
/* Raises an alert or, if an OPEN/ACKNOWLEDGED alert with the same DedupKey exists, increments its OccurrenceCount.
   Result set (1 row): AlertID BIGINT, IsNew BIT, OccurrenceCount INT, Status TINYINT */
CREATE PROCEDURE dbo.usp_AppAlert_Raise
    @AlertType     SMALLINT,
    @Severity      TINYINT,
    @DedupKey      NVARCHAR(200),
    @Title         NVARCHAR(200),
    @Message       NVARCHAR(2000)   = NULL,
    @EmployeeID    INT              = NULL,
    @DeviceID      UNIQUEIDENTIFIER = NULL,
    @DepartmentID  INT              = NULL,
    @ReferenceType TINYINT          = NULL,
    @ReferenceID   UNIQUEIDENTIFIER = NULL,
    @Latitude      DECIMAL(9,6)     = NULL,
    @Longitude     DECIMAL(9,6)     = NULL,
    @Details       NVARCHAR(4000)   = NULL,
    @OccurredUtc   DATETIME2(3)     = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @DedupKey IS NULL OR LEN(@DedupKey) = 0 THROW 50100, N'usp_AppAlert_Raise: @DedupKey is required.', 1;
    IF @AlertType NOT BETWEEN 1 AND 30 THROW 50101, N'usp_AppAlert_Raise: invalid @AlertType.', 1;
    IF @Severity NOT BETWEEN 1 AND 4 THROW 50102, N'usp_AppAlert_Raise: invalid @Severity.', 1;

    DECLARE @Now DATETIME2(3) = ISNULL(@OccurredUtc, SYSUTCDATETIME());
    DECLARE @AlertID BIGINT, @IsNew BIT = 0;
    DECLARE @OwnTran BIT = CASE WHEN @@TRANCOUNT = 0 THEN 1 ELSE 0 END;

    IF @DepartmentID IS NULL AND @EmployeeID IS NOT NULL
        SELECT @DepartmentID = DepartmentID FROM dbo.AppEmployee WHERE EmployeeID = @EmployeeID;

    BEGIN TRY
        IF @OwnTran = 1 BEGIN TRANSACTION;

        SELECT @AlertID = a.AlertID
        FROM dbo.AppAlert AS a WITH (UPDLOCK, HOLDLOCK)
        WHERE a.DedupKey = @DedupKey AND a.Status IN (1, 2);

        IF @AlertID IS NOT NULL
        BEGIN
            UPDATE dbo.AppAlert
               SET OccurrenceCount = OccurrenceCount + 1,
                   LastSeenUtc     = CASE WHEN @Now > LastSeenUtc THEN @Now ELSE LastSeenUtc END,
                   Severity        = CASE WHEN @Severity > Severity THEN @Severity ELSE Severity END,
                   Message         = ISNULL(@Message, Message),
                   Details         = ISNULL(@Details, Details),
                   Latitude        = ISNULL(@Latitude, Latitude),
                   Longitude       = ISNULL(@Longitude, Longitude)
             WHERE AlertID = @AlertID;
        END
        ELSE
        BEGIN
            INSERT dbo.AppAlert (AlertType, Severity, Status, DedupKey, Title, Message, Details, EmployeeID, DeviceID, DepartmentID,
                                 ReferenceType, ReferenceID, Latitude, Longitude, FirstSeenUtc, LastSeenUtc, OccurrenceCount)
            VALUES (@AlertType, @Severity, 1, @DedupKey, @Title, @Message, @Details, @EmployeeID, @DeviceID, @DepartmentID,
                    @ReferenceType, @ReferenceID, @Latitude, @Longitude, @Now, @Now, 1);
            SET @AlertID = SCOPE_IDENTITY();
            SET @IsNew = 1;
        END

        IF @OwnTran = 1 COMMIT TRANSACTION;

        SELECT a.AlertID, @IsNew AS IsNew, a.OccurrenceCount, a.Status
        FROM dbo.AppAlert AS a WHERE a.AlertID = @AlertID;
    END TRY
    BEGIN CATCH
        IF @OwnTran = 1 AND XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END;
GO

IF OBJECT_ID(N'dbo.usp_AppActivityTimeline_Add', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_AppActivityTimeline_Add;
GO
/* Adds a timeline event. Idempotent when @ReferenceID is supplied: (ReferenceType, ReferenceID, ActivityType) is unique;
   a repeat call updates VerificationStatus / EvidenceCount (when supplied) and returns the existing row.
   Result set (1 row): ActivityID BIGINT, IsNew BIT */
CREATE PROCEDURE dbo.usp_AppActivityTimeline_Add
    @EmployeeID         INT,
    @ActivityType       SMALLINT,
    @OccurredUtc        DATETIME2(3),
    @ActivityDateLocal  DATE,
    @Summary            NVARCHAR(500),
    @DeviceID           UNIQUEIDENTIFIER = NULL,
    @Latitude           DECIMAL(9,6)     = NULL,
    @Longitude          DECIMAL(9,6)     = NULL,
    @ReferenceType      TINYINT          = NULL,
    @ReferenceID        UNIQUEIDENTIFIER = NULL,
    @VerificationStatus TINYINT          = NULL,
    @EvidenceCount      INT              = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    IF @ActivityType NOT BETWEEN 1 AND 12 THROW 50110, N'usp_AppActivityTimeline_Add: invalid @ActivityType.', 1;
    IF @ReferenceID IS NOT NULL AND @ReferenceType IS NULL THROW 50111, N'usp_AppActivityTimeline_Add: @ReferenceType is required with @ReferenceID.', 1;

    DECLARE @ActivityID BIGINT, @IsNew BIT = 0;
    DECLARE @OwnTran BIT = CASE WHEN @@TRANCOUNT = 0 THEN 1 ELSE 0 END;

    BEGIN TRY
        IF @OwnTran = 1 BEGIN TRANSACTION;

        IF @ReferenceID IS NOT NULL
            SELECT @ActivityID = t.ActivityID
            FROM dbo.AppActivityTimeline AS t WITH (UPDLOCK, HOLDLOCK)
            WHERE t.ReferenceType = @ReferenceType AND t.ReferenceID = @ReferenceID AND t.ActivityType = @ActivityType;

        IF @ActivityID IS NOT NULL
        BEGIN
            UPDATE dbo.AppActivityTimeline
               SET VerificationStatus = ISNULL(@VerificationStatus, VerificationStatus),
                   EvidenceCount      = ISNULL(@EvidenceCount, EvidenceCount),
                   UpdatedUtc         = SYSUTCDATETIME()
             WHERE ActivityID = @ActivityID
               AND (@VerificationStatus IS NOT NULL OR @EvidenceCount IS NOT NULL);
        END
        ELSE
        BEGIN
            INSERT dbo.AppActivityTimeline (EmployeeID, DeviceID, ActivityType, ActivityDateLocal, OccurredUtc, Latitude, Longitude,
                                            ReferenceType, ReferenceID, Summary, VerificationStatus, EvidenceCount)
            VALUES (@EmployeeID, @DeviceID, @ActivityType, @ActivityDateLocal, @OccurredUtc, @Latitude, @Longitude,
                    @ReferenceType, @ReferenceID, @Summary, @VerificationStatus, ISNULL(@EvidenceCount, 0));
            SET @ActivityID = SCOPE_IDENTITY();
            SET @IsNew = 1;
        END

        IF @OwnTran = 1 COMMIT TRANSACTION;
        SELECT @ActivityID AS ActivityID, @IsNew AS IsNew;
    END TRY
    BEGIN CATCH
        IF @OwnTran = 1 AND XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END;
GO

IF OBJECT_ID(N'dbo.usp_AppSettings_Set', N'P') IS NOT NULL DROP PROCEDURE dbo.usp_AppSettings_Set;
GO
/* Sets a setting value at Global / Department / Employee scope.
   - The key must exist at Global scope (seeded definition: DataType, Min/Max).
   - Values are validated by DataType (int|decimal|bool|string|time "HH:mm") and Min/Max; bools normalised to true/false.
   - @SettingValue NULL with a Department/Employee scope removes the override.
   - Writes AppSettingsHistory and increments AppSettingsVersion in the same transaction.
   Result set (1 row): SettingsVersion BIGINT, Changed BIT, StoredValue NVARCHAR(1000) */
CREATE PROCEDURE dbo.usp_AppSettings_Set
    @SettingKey   VARCHAR(100),
    @ScopeType    VARCHAR(20)    = 'Global',
    @ScopeID      INT            = NULL,
    @SettingValue NVARCHAR(1000),
    @ChangedBy    INT            = NULL,
    @Reason       NVARCHAR(500)  = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @DataType VARCHAR(10), @Category VARCHAR(30), @Description NVARCHAR(500), @DefaultValue NVARCHAR(1000),
            @Min DECIMAL(18,4), @Max DECIMAL(18,4), @Visible BIT, @Num DECIMAL(18,4), @Msg NVARCHAR(400);
    DECLARE @Value NVARCHAR(1000) = LTRIM(RTRIM(@SettingValue));

    IF @ScopeType NOT IN ('Global', 'Department', 'Employee')
        THROW 50120, N'usp_AppSettings_Set: @ScopeType must be Global, Department or Employee.', 1;
    IF @ScopeType = 'Global' SET @ScopeID = NULL;
    IF @ScopeType <> 'Global' AND @ScopeID IS NULL
        THROW 50121, N'usp_AppSettings_Set: @ScopeID is required for Department/Employee scope.', 1;
    IF @ScopeType = 'Department' AND NOT EXISTS (SELECT 1 FROM dbo.AppDepartment WHERE DepartmentID = @ScopeID)
        THROW 50122, N'usp_AppSettings_Set: department not found.', 1;
    IF @ScopeType = 'Employee' AND NOT EXISTS (SELECT 1 FROM dbo.AppEmployee WHERE EmployeeID = @ScopeID)
        THROW 50123, N'usp_AppSettings_Set: employee not found.', 1;

    SELECT @DataType = DataType, @Category = Category, @Description = Description, @DefaultValue = DefaultValue,
           @Min = MinValue, @Max = MaxValue, @Visible = IsEmployeeVisible
    FROM dbo.AppSettings
    WHERE SettingKey = @SettingKey AND ScopeType = 'Global';

    IF @DataType IS NULL
    BEGIN
        SET @Msg = N'usp_AppSettings_Set: unknown setting key ''' + ISNULL(CAST(@SettingKey AS NVARCHAR(100)), N'NULL') + N'''.';
        THROW 50124, @Msg, 1;
    END
    IF @Value IS NULL AND @ScopeType = 'Global'
        THROW 50125, N'usp_AppSettings_Set: a Global setting cannot be NULL.', 1;

    IF @Value IS NOT NULL
    BEGIN
        IF @DataType = 'bool'
        BEGIN
            SET @Value = CASE LOWER(@Value) WHEN N'true' THEN N'true' WHEN N'1' THEN N'true' WHEN N'yes' THEN N'true'
                                            WHEN N'false' THEN N'false' WHEN N'0' THEN N'false' WHEN N'no' THEN N'false' END;
            IF @Value IS NULL THROW 50126, N'usp_AppSettings_Set: value must be true or false.', 1;
        END
        ELSE IF @DataType = 'int'
        BEGIN
            IF @Value LIKE N'%[^0-9-]%' OR TRY_CONVERT(BIGINT, @Value) IS NULL
                THROW 50127, N'usp_AppSettings_Set: value must be an integer.', 1;
            SET @Num = CONVERT(DECIMAL(18,4), CONVERT(BIGINT, @Value));
        END
        ELSE IF @DataType = 'decimal'
        BEGIN
            IF @Value LIKE N'%[^0-9.-]%' OR TRY_CONVERT(DECIMAL(18,4), @Value) IS NULL
                THROW 50128, N'usp_AppSettings_Set: value must be a decimal number (invariant culture, dot separator).', 1;
            SET @Num = CONVERT(DECIMAL(18,4), @Value);
        END
        ELSE IF @DataType = 'time'
        BEGIN
            IF @Value NOT LIKE N'[0-2][0-9]:[0-5][0-9]' OR TRY_CONVERT(TIME(0), @Value) IS NULL
                THROW 50129, N'usp_AppSettings_Set: value must be a time HH:mm.', 1;
        END

        IF @Num IS NOT NULL AND ((@Min IS NOT NULL AND @Num < @Min) OR (@Max IS NOT NULL AND @Num > @Max))
        BEGIN
            SET @Msg = N'usp_AppSettings_Set: value for ' + CAST(@SettingKey AS NVARCHAR(100)) + N' must be between '
                     + ISNULL(CONVERT(NVARCHAR(30), @Min), N'-inf') + N' and ' + ISNULL(CONVERT(NVARCHAR(30), @Max), N'+inf') + N'.';
            THROW 50130, @Msg, 1;
        END
    END

    DECLARE @OwnTran BIT = CASE WHEN @@TRANCOUNT = 0 THEN 1 ELSE 0 END;
    DECLARE @Exists BIT = 0, @OldValue NVARCHAR(1000), @NewVersion BIGINT, @Changed BIT = 0;
    DECLARE @Ver TABLE (Version BIGINT);
    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();

    BEGIN TRY
        IF @OwnTran = 1 BEGIN TRANSACTION;

        SELECT @Exists = 1, @OldValue = s.SettingValue
        FROM dbo.AppSettings AS s WITH (UPDLOCK, HOLDLOCK)
        WHERE s.SettingKey = @SettingKey AND s.ScopeType = @ScopeType
          AND ((@ScopeID IS NULL AND s.ScopeID IS NULL) OR s.ScopeID = @ScopeID);

        -- Explicit two-valued comparison (NULL-safe, case-sensitive via binary compare).
        DECLARE @Same BIT = CASE WHEN @Exists = 0 AND @Value IS NULL THEN 1
                                 WHEN @Exists = 1 AND @OldValue IS NULL AND @Value IS NULL THEN 1
                                 WHEN @Exists = 1 AND @OldValue IS NOT NULL AND @Value IS NOT NULL
                                      AND CAST(@OldValue AS VARBINARY(2000)) = CAST(@Value AS VARBINARY(2000)) THEN 1
                                 ELSE 0 END;
        IF @Same = 0
        BEGIN
            SET @Changed = 1;

            IF @Value IS NULL
                DELETE dbo.AppSettings
                 WHERE SettingKey = @SettingKey AND ScopeType = @ScopeType AND ScopeID = @ScopeID;
            ELSE IF @Exists = 1
                UPDATE dbo.AppSettings
                   SET SettingValue = @Value, UpdatedUtc = @Now, UpdatedByEmployeeID = @ChangedBy
                 WHERE SettingKey = @SettingKey AND ScopeType = @ScopeType
                   AND ((@ScopeID IS NULL AND ScopeID IS NULL) OR ScopeID = @ScopeID);
            ELSE
                INSERT dbo.AppSettings (SettingKey, ScopeType, ScopeID, SettingValue, DataType, Category, Description, DefaultValue,
                                        MinValue, MaxValue, IsEmployeeVisible, UpdatedUtc, UpdatedByEmployeeID)
                VALUES (@SettingKey, @ScopeType, @ScopeID, @Value, @DataType, @Category, @Description, @DefaultValue,
                        @Min, @Max, @Visible, @Now, @ChangedBy);

            UPDATE dbo.AppSettingsVersion
               SET Version = Version + 1, UpdatedUtc = @Now
            OUTPUT inserted.Version INTO @Ver (Version)
             WHERE SettingsVersionID = 1;

            SELECT @NewVersion = Version FROM @Ver;
            IF @NewVersion IS NULL
            BEGIN
                INSERT dbo.AppSettingsVersion (SettingsVersionID, Version, UpdatedUtc) VALUES (1, 1, @Now);
                SET @NewVersion = 1;
            END

            INSERT dbo.AppSettingsHistory (SettingKey, ScopeType, ScopeID, OldValue, NewValue, SettingsVersion, ChangedByEmployeeID, ChangedUtc, Reason)
            VALUES (@SettingKey, @ScopeType, @ScopeID, @OldValue, @Value, @NewVersion, @ChangedBy, @Now, @Reason);
        END
        ELSE
            SELECT @NewVersion = Version FROM dbo.AppSettingsVersion WHERE SettingsVersionID = 1;

        IF @OwnTran = 1 COMMIT TRANSACTION;
        SELECT @NewVersion AS SettingsVersion, @Changed AS Changed, @Value AS StoredValue;
    END TRY
    BEGIN CATCH
        IF @OwnTran = 1 AND XACT_STATE() <> 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END;
GO
