-- =====================================================================================================
-- 0002_Attendance_Duty_Evidence.sql  —  Attendance, duty (tracking) sessions, evidence, verification results
-- Offline transaction tables: client GUID PK NONCLUSTERED (idempotency key) + RowNo IDENTITY UNIQUE CLUSTERED.
-- Idempotent: safe to re-run.
-- =====================================================================================================

-- Procedures/views/filtered indexes require these; set explicitly so the script is safe in sqlcmd/SSMS too.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.AppAttendance', N'U') IS NULL
CREATE TABLE dbo.AppAttendance
(
    AttendanceID              UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_AppAttendance PRIMARY KEY NONCLUSTERED,
    RowNo                     BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT UX_AppAttendance_RowNo UNIQUE CLUSTERED,
    EmployeeID                INT              NOT NULL CONSTRAINT FK_AppAttendance_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    DeviceID                  UNIQUEIDENTIFIER NOT NULL CONSTRAINT FK_AppAttendance_AppDeviceRegistration REFERENCES dbo.AppDeviceRegistration (DeviceID),
    AttendanceType            TINYINT          NOT NULL,   -- AttendanceType
    Category                  TINYINT          NOT NULL,   -- AttendanceCategory
    ReportingLocationID       INT              NULL CONSTRAINT FK_AppAttendance_AppReportingLocation REFERENCES dbo.AppReportingLocation (ReportingLocationID),
    AttendanceDateLocal       DATE             NOT NULL,   -- IST business date derived server-side from DeviceCaptureTimeUtc
    DeviceCaptureTimeUtc      DATETIME2(3)     NOT NULL,
    ServerReceivedUtc         DATETIME2(3)     NOT NULL CONSTRAINT DF_AppAttendance_ServerReceivedUtc DEFAULT (SYSUTCDATETIME()),
    -- GeoFix (all NULL when no fix was available; coordinates are never invented)
    Latitude                  DECIMAL(9,6)     NULL,
    Longitude                 DECIMAL(9,6)     NULL,
    AccuracyMeters            DECIMAL(8,2)     NULL,
    AltitudeMeters            DECIMAL(8,2)     NULL,
    SpeedMps                  DECIMAL(8,2)     NULL,
    HeadingDegrees            DECIMAL(8,2)     NULL,
    FixTimeUtc                DATETIME2(3)     NULL,
    LocationProvider          VARCHAR(20)      NULL,
    IsMockLocation            BIT              NULL,
    -- DeviceSignals
    MockLocationAppDetected   BIT              NOT NULL CONSTRAINT DF_AppAttendance_MockLocationAppDetected DEFAULT (0),
    DeveloperOptionsEnabled   BIT              NOT NULL CONSTRAINT DF_AppAttendance_DeveloperOptionsEnabled DEFAULT (0),
    RootIndicators            BIT              NOT NULL CONSTRAINT DF_AppAttendance_RootIndicators DEFAULT (0),
    IsEmulator                BIT              NOT NULL CONSTRAINT DF_AppAttendance_IsEmulator DEFAULT (0),
    AutoTimeEnabled           BIT              NOT NULL CONSTRAINT DF_AppAttendance_AutoTimeEnabled DEFAULT (1),
    BatteryPercent            TINYINT          NULL,
    IsCharging                BIT              NULL,
    NetworkType               NVARCHAR(30)     NULL,
    Remarks                   NVARCHAR(1000)   NULL,
    CapturedOffline           BIT              NOT NULL CONSTRAINT DF_AppAttendance_CapturedOffline DEFAULT (0),
    SettingsVersion           BIGINT           NOT NULL CONSTRAINT DF_AppAttendance_SettingsVersion DEFAULT (0),
    ClockSkewSeconds          INT              NULL,
    -- Server computed
    DistanceFromLocationMeters DECIMAL(10,2)   NULL,
    InsideGeofence            BIT              NULL,
    EvidenceDeclaredCount     TINYINT          NOT NULL CONSTRAINT DF_AppAttendance_EvidenceDeclaredCount DEFAULT (0),
    VerificationStatus        TINYINT          NOT NULL CONSTRAINT DF_AppAttendance_VerificationStatus DEFAULT (0),
    RiskScore                 INT              NOT NULL CONSTRAINT DF_AppAttendance_RiskScore DEFAULT (0),
    RiskLevel                 TINYINT          NOT NULL CONSTRAINT DF_AppAttendance_RiskLevel DEFAULT (0),
    Flags                     NVARCHAR(1000)   NULL,       -- comma separated rule codes (e.g. GEOFENCE_OUTSIDE,MOCK_LOCATION)
    ReviewedByEmployeeID      INT              NULL CONSTRAINT FK_AppAttendance_AppEmployee_Reviewer REFERENCES dbo.AppEmployee (EmployeeID),
    ReviewedUtc               DATETIME2(3)     NULL,
    ReviewerRemarks           NVARCHAR(1000)   NULL,
    UpdatedUtc                DATETIME2(3)     NULL,
    CONSTRAINT CK_AppAttendance_AttendanceType CHECK (AttendanceType BETWEEN 1 AND 2),
    CONSTRAINT CK_AppAttendance_Category CHECK (Category BETWEEN 1 AND 5),
    CONSTRAINT CK_AppAttendance_VerificationStatus CHECK (VerificationStatus BETWEEN 0 AND 4),
    CONSTRAINT CK_AppAttendance_RiskLevel CHECK (RiskLevel BETWEEN 0 AND 4),
    CONSTRAINT CK_AppAttendance_LatLon CHECK ((Latitude IS NULL AND Longitude IS NULL) OR (Latitude BETWEEN -90 AND 90 AND Longitude BETWEEN -180 AND 180)),
    CONSTRAINT CK_AppAttendance_BatteryPercent CHECK (BatteryPercent IS NULL OR BatteryPercent <= 100)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppAttendance_EmployeeID_AttendanceDateLocal' AND object_id = OBJECT_ID(N'dbo.AppAttendance'))
    CREATE NONCLUSTERED INDEX IX_AppAttendance_EmployeeID_AttendanceDateLocal ON dbo.AppAttendance (EmployeeID, AttendanceDateLocal, AttendanceType)
        INCLUDE (DeviceCaptureTimeUtc, Category, VerificationStatus, RiskLevel, InsideGeofence);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppAttendance_AttendanceDateLocal' AND object_id = OBJECT_ID(N'dbo.AppAttendance'))
    CREATE NONCLUSTERED INDEX IX_AppAttendance_AttendanceDateLocal ON dbo.AppAttendance (AttendanceDateLocal, AttendanceType)
        INCLUDE (EmployeeID, DeviceCaptureTimeUtc, VerificationStatus, RiskLevel);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppAttendance_VerificationQueue' AND object_id = OBJECT_ID(N'dbo.AppAttendance'))
    CREATE NONCLUSTERED INDEX IX_AppAttendance_VerificationQueue ON dbo.AppAttendance (VerificationStatus, ServerReceivedUtc)
        INCLUDE (EmployeeID, RiskLevel) WHERE VerificationStatus IN (0, 1, 3);
GO

-- Status: 1 Pending, 2 Approved, 3 Rejected
IF OBJECT_ID(N'dbo.AppAttendanceCorrection', N'U') IS NULL
CREATE TABLE dbo.AppAttendanceCorrection
(
    AttendanceCorrectionID BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppAttendanceCorrection PRIMARY KEY,
    AttendanceID           UNIQUEIDENTIFIER NULL CONSTRAINT FK_AppAttendanceCorrection_AppAttendance REFERENCES dbo.AppAttendance (AttendanceID),
    EmployeeID             INT              NOT NULL CONSTRAINT FK_AppAttendanceCorrection_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    CorrectionDateLocal    DATE             NOT NULL,
    CorrectionType         VARCHAR(30)      NOT NULL,   -- MissedCheckIn|MissedCheckOut|WrongCategory|TimeCorrection|Other
    FieldName              VARCHAR(50)      NULL,
    OldValue               NVARCHAR(500)    NULL,
    NewValue               NVARCHAR(500)    NULL,
    Reason                 NVARCHAR(1000)   NOT NULL,
    Status                 TINYINT          NOT NULL CONSTRAINT DF_AppAttendanceCorrection_Status DEFAULT (1),
    RequestedByEmployeeID  INT              NOT NULL CONSTRAINT FK_AppAttendanceCorrection_AppEmployee_Requester REFERENCES dbo.AppEmployee (EmployeeID),
    RequestedUtc           DATETIME2(3)     NOT NULL CONSTRAINT DF_AppAttendanceCorrection_RequestedUtc DEFAULT (SYSUTCDATETIME()),
    DecidedByEmployeeID    INT              NULL CONSTRAINT FK_AppAttendanceCorrection_AppEmployee_Decider REFERENCES dbo.AppEmployee (EmployeeID),
    DecidedUtc             DATETIME2(3)     NULL,
    DecisionRemarks        NVARCHAR(1000)   NULL,
    CONSTRAINT CK_AppAttendanceCorrection_Status CHECK (Status BETWEEN 1 AND 3)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppAttendanceCorrection_EmployeeID_CorrectionDateLocal' AND object_id = OBJECT_ID(N'dbo.AppAttendanceCorrection'))
    CREATE NONCLUSTERED INDEX IX_AppAttendanceCorrection_EmployeeID_CorrectionDateLocal ON dbo.AppAttendanceCorrection (EmployeeID, CorrectionDateLocal) INCLUDE (Status);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppAttendanceCorrection_AttendanceID' AND object_id = OBJECT_ID(N'dbo.AppAttendanceCorrection'))
    CREATE NONCLUSTERED INDEX IX_AppAttendanceCorrection_AttendanceID ON dbo.AppAttendanceCorrection (AttendanceID) WHERE AttendanceID IS NOT NULL;
GO

-- ---------------------------------------------------------------- Duty session (= tracking session)
IF OBJECT_ID(N'dbo.AppDutySession', N'U') IS NULL
CREATE TABLE dbo.AppDutySession
(
    DutySessionID             UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_AppDutySession PRIMARY KEY NONCLUSTERED,
    RowNo                     BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT UX_AppDutySession_RowNo UNIQUE CLUSTERED,
    EmployeeID                INT              NOT NULL CONSTRAINT FK_AppDutySession_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    DeviceID                  UNIQUEIDENTIFIER NOT NULL CONSTRAINT FK_AppDutySession_AppDeviceRegistration REFERENCES dbo.AppDeviceRegistration (DeviceID),
    Status                    TINYINT          NOT NULL CONSTRAINT DF_AppDutySession_Status DEFAULT (1),   -- DutyStatus
    StartDateLocal            DATE             NOT NULL,
    TrackingIntervalSeconds   INT              NOT NULL,
    SettingsVersion           BIGINT           NOT NULL CONSTRAINT DF_AppDutySession_SettingsVersion DEFAULT (0),
    -- Start (DutyStartRequest)
    DeviceStartTimeUtc        DATETIME2(3)     NOT NULL,
    ServerStartReceivedUtc    DATETIME2(3)     NOT NULL CONSTRAINT DF_AppDutySession_ServerStartReceivedUtc DEFAULT (SYSUTCDATETIME()),
    StartLatitude             DECIMAL(9,6)     NULL,
    StartLongitude            DECIMAL(9,6)     NULL,
    StartAccuracyMeters       DECIMAL(8,2)     NULL,
    StartAltitudeMeters       DECIMAL(8,2)     NULL,
    StartFixTimeUtc           DATETIME2(3)     NULL,
    StartLocationProvider     VARCHAR(20)      NULL,
    StartIsMockLocation       BIT              NULL,
    StartCapturedOffline      BIT              NOT NULL CONSTRAINT DF_AppDutySession_StartCapturedOffline DEFAULT (0),
    StartClockSkewSeconds     INT              NULL,
    MockLocationAppDetected   BIT              NOT NULL CONSTRAINT DF_AppDutySession_MockLocationAppDetected DEFAULT (0),
    DeveloperOptionsEnabled   BIT              NOT NULL CONSTRAINT DF_AppDutySession_DeveloperOptionsEnabled DEFAULT (0),
    RootIndicators            BIT              NOT NULL CONSTRAINT DF_AppDutySession_RootIndicators DEFAULT (0),
    IsEmulator                BIT              NOT NULL CONSTRAINT DF_AppDutySession_IsEmulator DEFAULT (0),
    AutoTimeEnabled           BIT              NOT NULL CONSTRAINT DF_AppDutySession_AutoTimeEnabled DEFAULT (1),
    StartBatteryPercent       TINYINT          NULL,
    StartIsCharging           BIT              NULL,
    StartNetworkType          NVARCHAR(30)     NULL,
    -- End (DutyEndRequest)
    DeviceEndTimeUtc          DATETIME2(3)     NULL,
    ServerEndReceivedUtc      DATETIME2(3)     NULL,
    EndLatitude               DECIMAL(9,6)     NULL,
    EndLongitude              DECIMAL(9,6)     NULL,
    EndAccuracyMeters         DECIMAL(8,2)     NULL,
    EndAltitudeMeters         DECIMAL(8,2)     NULL,
    EndFixTimeUtc             DATETIME2(3)     NULL,
    EndLocationProvider       VARCHAR(20)      NULL,
    EndIsMockLocation         BIT              NULL,
    EndReason                 VARCHAR(30)      NULL,       -- Employee|DutyWindowExpired|Logout|ServerForced
    EndCapturedOffline        BIT              NULL,
    -- GPS statistics maintained by usp_AppEmployeeGPSLog_InsertBatch
    PointsReceived            INT              NOT NULL CONSTRAINT DF_AppDutySession_PointsReceived DEFAULT (0),
    FirstPointUtc             DATETIME2(3)     NULL,
    LastPointUtc              DATETIME2(3)     NULL,
    LastPointReceivedUtc      DATETIME2(3)     NULL,
    GpsDistanceKm             DECIMAL(9,3)     NULL,       -- GPS-derived, computed by workers (not odometer)
    VerificationStatus        TINYINT          NOT NULL CONSTRAINT DF_AppDutySession_VerificationStatus DEFAULT (0),
    RiskScore                 INT              NOT NULL CONSTRAINT DF_AppDutySession_RiskScore DEFAULT (0),
    RiskLevel                 TINYINT          NOT NULL CONSTRAINT DF_AppDutySession_RiskLevel DEFAULT (0),
    Flags                     NVARCHAR(1000)   NULL,
    UpdatedUtc                DATETIME2(3)     NULL,
    CONSTRAINT CK_AppDutySession_Status CHECK (Status BETWEEN 1 AND 3),
    CONSTRAINT CK_AppDutySession_EndReason CHECK (EndReason IS NULL OR EndReason IN ('Employee', 'DutyWindowExpired', 'Logout', 'ServerForced')),
    CONSTRAINT CK_AppDutySession_TrackingIntervalSeconds CHECK (TrackingIntervalSeconds BETWEEN 5 AND 86400),
    CONSTRAINT CK_AppDutySession_VerificationStatus CHECK (VerificationStatus BETWEEN 0 AND 4),
    CONSTRAINT CK_AppDutySession_RiskLevel CHECK (RiskLevel BETWEEN 0 AND 4),
    CONSTRAINT CK_AppDutySession_StartLatLon CHECK ((StartLatitude IS NULL AND StartLongitude IS NULL) OR (StartLatitude BETWEEN -90 AND 90 AND StartLongitude BETWEEN -180 AND 180)),
    CONSTRAINT CK_AppDutySession_EndLatLon CHECK ((EndLatitude IS NULL AND EndLongitude IS NULL) OR (EndLatitude BETWEEN -90 AND 90 AND EndLongitude BETWEEN -180 AND 180))
);
GO
-- Active session per employee (AllowConcurrentDutySessions decides in the API whether >1 is allowed, so not UNIQUE).
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppDutySession_EmployeeID_Active' AND object_id = OBJECT_ID(N'dbo.AppDutySession'))
    CREATE NONCLUSTERED INDEX IX_AppDutySession_EmployeeID_Active ON dbo.AppDutySession (EmployeeID)
        INCLUDE (DutySessionID, DeviceID, DeviceStartTimeUtc, TrackingIntervalSeconds, LastPointUtc) WHERE Status = 1;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppDutySession_EmployeeID_StartDateLocal' AND object_id = OBJECT_ID(N'dbo.AppDutySession'))
    CREATE NONCLUSTERED INDEX IX_AppDutySession_EmployeeID_StartDateLocal ON dbo.AppDutySession (EmployeeID, StartDateLocal)
        INCLUDE (Status, DeviceStartTimeUtc, DeviceEndTimeUtc, PointsReceived);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppDutySession_StartDateLocal_Status' AND object_id = OBJECT_ID(N'dbo.AppDutySession'))
    CREATE NONCLUSTERED INDEX IX_AppDutySession_StartDateLocal_Status ON dbo.AppDutySession (StartDateLocal, Status) INCLUDE (EmployeeID);
GO

-- ---------------------------------------------------------------- Evidence (metadata only; binaries live in the NTFS evidence store)
-- OwnerType: 1 Attendance, 2 DutySession, 3 Visit, 4 Fuel. OwnerID = the owner transaction GUID (polymorphic, no FK).
-- RetentionStatus: 0 Active, 1 MarkedForDeletion, 2 FileDeleted, 3 LegalHold
IF OBJECT_ID(N'dbo.AppEvidence', N'U') IS NULL
CREATE TABLE dbo.AppEvidence
(
    EvidenceID            UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_AppEvidence PRIMARY KEY NONCLUSTERED,
    RowNo                 BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT UX_AppEvidence_RowNo UNIQUE CLUSTERED,
    OwnerType             TINYINT          NOT NULL,
    OwnerID               UNIQUEIDENTIFIER NOT NULL,
    EmployeeID            INT              NOT NULL CONSTRAINT FK_AppEvidence_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    Kind                  TINYINT          NOT NULL,   -- EvidenceKind
    DeclaredSha256        CHAR(64)         NOT NULL,   -- from EvidenceRef.Sha256 (device-computed)
    DeclaredSizeBytes     BIGINT           NOT NULL,
    ContentType           VARCHAR(100)     NOT NULL CONSTRAINT DF_AppEvidence_ContentType DEFAULT ('image/jpeg'),
    CapturedUtc           DATETIME2(3)     NOT NULL,
    DeclaredUtc           DATETIME2(3)     NOT NULL CONSTRAINT DF_AppEvidence_DeclaredUtc DEFAULT (SYSUTCDATETIME()),
    -- Device quality checks (EvidenceRef)
    SharpnessScore        DECIMAL(5,4)     NULL,
    BrightnessScore       DECIMAL(5,4)     NULL,
    FacesDetected         TINYINT          NULL,
    LivenessPassed        BIT              NULL,
    -- Server side (filled on PUT evidence/{id})
    ReceivedUtc           DATETIME2(3)     NULL,       -- NULL until the binary arrives
    StoredSha256          CHAR(64)         NULL,
    StoredSizeBytes       BIGINT           NULL,
    StoragePath           NVARCHAR(400)    NULL,       -- relative path in evidence store (GUID file name)
    ImageWidth            INT              NULL,
    ImageHeight           INT              NULL,
    ServerFacesDetected   TINYINT          NULL,
    PerceptualHash        BIGINT           NULL,       -- 64-bit dHash for near-duplicate (reuse) detection
    DuplicateOfEvidenceID UNIQUEIDENTIFIER NULL,
    AvScanStatus          TINYINT          NULL,       -- NULL not scanned, 1 clean, 2 infected, 3 error
    UploadAttempts        INT              NOT NULL CONSTRAINT DF_AppEvidence_UploadAttempts DEFAULT (0),
    LastUploadError       NVARCHAR(500)    NULL,
    RetentionStatus       TINYINT          NOT NULL CONSTRAINT DF_AppEvidence_RetentionStatus DEFAULT (0),
    MarkedForDeletionUtc  DATETIME2(3)     NULL,
    FileDeletedUtc        DATETIME2(3)     NULL,
    CONSTRAINT CK_AppEvidence_OwnerType CHECK (OwnerType BETWEEN 1 AND 4),
    CONSTRAINT CK_AppEvidence_Kind CHECK (Kind IN (1, 2, 10, 11, 12, 13, 14, 20, 21, 22, 23, 24, 25)),
    CONSTRAINT CK_AppEvidence_DeclaredSha256 CHECK (LEN(DeclaredSha256) = 64 AND DeclaredSha256 COLLATE Latin1_General_BIN NOT LIKE '%[^0-9a-f]%'),
    CONSTRAINT CK_AppEvidence_StoredSha256 CHECK (StoredSha256 IS NULL OR (LEN(StoredSha256) = 64 AND StoredSha256 COLLATE Latin1_General_BIN NOT LIKE '%[^0-9a-f]%')),
    CONSTRAINT CK_AppEvidence_DeclaredSizeBytes CHECK (DeclaredSizeBytes >= 0),
    CONSTRAINT CK_AppEvidence_RetentionStatus CHECK (RetentionStatus BETWEEN 0 AND 3),
    CONSTRAINT CK_AppEvidence_Scores CHECK ((SharpnessScore IS NULL OR SharpnessScore BETWEEN 0 AND 1) AND (BrightnessScore IS NULL OR BrightnessScore BETWEEN 0 AND 1))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppEvidence_OwnerType_OwnerID' AND object_id = OBJECT_ID(N'dbo.AppEvidence'))
    CREATE NONCLUSTERED INDEX IX_AppEvidence_OwnerType_OwnerID ON dbo.AppEvidence (OwnerType, OwnerID)
        INCLUDE (Kind, ReceivedUtc, DeclaredSha256, RetentionStatus);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppEvidence_DeclaredSha256' AND object_id = OBJECT_ID(N'dbo.AppEvidence'))
    CREATE NONCLUSTERED INDEX IX_AppEvidence_DeclaredSha256 ON dbo.AppEvidence (DeclaredSha256) INCLUDE (OwnerType, OwnerID, EmployeeID, Kind);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppEvidence_PerceptualHash' AND object_id = OBJECT_ID(N'dbo.AppEvidence'))
    CREATE NONCLUSTERED INDEX IX_AppEvidence_PerceptualHash ON dbo.AppEvidence (PerceptualHash) INCLUDE (OwnerType, OwnerID, EmployeeID, Kind) WHERE PerceptualHash IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppEvidence_Missing' AND object_id = OBJECT_ID(N'dbo.AppEvidence'))
    CREATE NONCLUSTERED INDEX IX_AppEvidence_Missing ON dbo.AppEvidence (DeclaredUtc) INCLUDE (EmployeeID, OwnerType, OwnerID) WHERE ReceivedUtc IS NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppEvidence_EmployeeID_CapturedUtc' AND object_id = OBJECT_ID(N'dbo.AppEvidence'))
    CREATE NONCLUSTERED INDEX IX_AppEvidence_EmployeeID_CapturedUtc ON dbo.AppEvidence (EmployeeID, CapturedUtc) INCLUDE (Kind, OwnerType);
GO

-- ---------------------------------------------------------------- Rule-level verification results (any owner)
-- Source: 'Server' (rule engine), 'AI' (Ollama/OCR), 'Reviewer' (human)
IF OBJECT_ID(N'dbo.AppVerificationResult', N'U') IS NULL
CREATE TABLE dbo.AppVerificationResult
(
    VerificationResultID BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppVerificationResult PRIMARY KEY,
    OwnerType            TINYINT          NOT NULL,
    OwnerID              UNIQUEIDENTIFIER NOT NULL,
    RuleCode             VARCHAR(50)      NOT NULL,
    Passed               BIT              NOT NULL,
    ScoreContribution    INT              NOT NULL CONSTRAINT DF_AppVerificationResult_ScoreContribution DEFAULT (0),
    Details              NVARCHAR(1000)   NULL,      -- human readable explanation (flags never assert fraud)
    Source               VARCHAR(10)      NOT NULL CONSTRAINT DF_AppVerificationResult_Source DEFAULT ('Server'),
    RuleVersion          INT              NOT NULL CONSTRAINT DF_AppVerificationResult_RuleVersion DEFAULT (1),
    EvaluatedUtc         DATETIME2(3)     NOT NULL CONSTRAINT DF_AppVerificationResult_EvaluatedUtc DEFAULT (SYSUTCDATETIME()),
    EvaluatedByEmployeeID INT             NULL,
    CONSTRAINT CK_AppVerificationResult_OwnerType CHECK (OwnerType BETWEEN 1 AND 4),
    CONSTRAINT CK_AppVerificationResult_Source CHECK (Source IN ('Server', 'AI', 'Reviewer'))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppVerificationResult_OwnerType_OwnerID' AND object_id = OBJECT_ID(N'dbo.AppVerificationResult'))
    CREATE NONCLUSTERED INDEX IX_AppVerificationResult_OwnerType_OwnerID ON dbo.AppVerificationResult (OwnerType, OwnerID)
        INCLUDE (RuleCode, Passed, ScoreContribution, Source, EvaluatedUtc);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppVerificationResult_RuleCode_EvaluatedUtc' AND object_id = OBJECT_ID(N'dbo.AppVerificationResult'))
    CREATE NONCLUSTERED INDEX IX_AppVerificationResult_RuleCode_EvaluatedUtc ON dbo.AppVerificationResult (RuleCode, EvaluatedUtc) INCLUDE (Passed) WHERE Passed = 0;
GO
