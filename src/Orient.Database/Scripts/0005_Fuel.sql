-- =====================================================================================================
-- 0005_Fuel.sql  —  Vehicles, stations, fuel transactions with OCR detected/final values, fraud alerts
-- Idempotent: safe to re-run.
-- =====================================================================================================

-- Procedures/views/filtered indexes require these; set explicitly so the script is safe in sqlcmd/SSMS too.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF OBJECT_ID(N'dbo.AppVehicleMaster', N'U') IS NULL
CREATE TABLE dbo.AppVehicleMaster
(
    VehicleID                 INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppVehicleMaster PRIMARY KEY,
    RegistrationNumber        NVARCHAR(20)     NOT NULL,   -- as displayed (e.g. "MH 12 AB 1234")
    RegistrationNormalized    VARCHAR(20)      NOT NULL,   -- Orient.Domain VehicleNumber.Normalize (upper, no spaces/dashes)
    MakeModel                 NVARCHAR(100)    NULL,
    VehicleType               VARCHAR(20)      NULL,       -- TwoWheeler|Car|Van|Truck|Other
    FuelType                  TINYINT          NOT NULL,   -- FuelType
    TankCapacity              DECIMAL(9,3)     NULL,       -- litres (kg for CNG)
    ExpectedEfficiency        DECIMAL(9,2)     NULL,       -- km per litre/kg
    LastAcceptedOdometerKm    BIGINT           NULL,
    LastAcceptedOdometerUtc   DATETIME2(3)     NULL,
    LastFuelTransactionID     UNIQUEIDENTIFIER NULL,
    DepartmentID              INT              NULL CONSTRAINT FK_AppVehicleMaster_AppDepartment REFERENCES dbo.AppDepartment (DepartmentID),
    IsActive                  BIT              NOT NULL CONSTRAINT DF_AppVehicleMaster_IsActive DEFAULT (1),
    CreatedUtc                DATETIME2(3)     NOT NULL CONSTRAINT DF_AppVehicleMaster_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedUtc                DATETIME2(3)     NULL,
    UpdatedByEmployeeID       INT              NULL,
    CONSTRAINT UX_AppVehicleMaster_RegistrationNormalized UNIQUE (RegistrationNormalized),
    CONSTRAINT CK_AppVehicleMaster_FuelType CHECK (FuelType BETWEEN 1 AND 3),
    CONSTRAINT CK_AppVehicleMaster_TankCapacity CHECK (TankCapacity IS NULL OR TankCapacity > 0),
    CONSTRAINT CK_AppVehicleMaster_LastAcceptedOdometerKm CHECK (LastAcceptedOdometerKm IS NULL OR LastAcceptedOdometerKm >= 0)
);
GO

IF OBJECT_ID(N'dbo.AppVehicleAssignment', N'U') IS NULL
CREATE TABLE dbo.AppVehicleAssignment
(
    VehicleAssignmentID  INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppVehicleAssignment PRIMARY KEY,
    VehicleID            INT          NOT NULL CONSTRAINT FK_AppVehicleAssignment_AppVehicleMaster REFERENCES dbo.AppVehicleMaster (VehicleID),
    EmployeeID           INT          NOT NULL CONSTRAINT FK_AppVehicleAssignment_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    FromDateLocal        DATE         NOT NULL,
    ToDateLocal          DATE         NULL,       -- NULL = open ended
    IsPrimary            BIT          NOT NULL CONSTRAINT DF_AppVehicleAssignment_IsPrimary DEFAULT (1),
    AssignedByEmployeeID INT          NULL CONSTRAINT FK_AppVehicleAssignment_AppEmployee_AssignedBy REFERENCES dbo.AppEmployee (EmployeeID),
    CreatedUtc           DATETIME2(3) NOT NULL CONSTRAINT DF_AppVehicleAssignment_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_AppVehicleAssignment_Dates CHECK (ToDateLocal IS NULL OR ToDateLocal >= FromDateLocal)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppVehicleAssignment_EmployeeID_VehicleID' AND object_id = OBJECT_ID(N'dbo.AppVehicleAssignment'))
    CREATE NONCLUSTERED INDEX IX_AppVehicleAssignment_EmployeeID_VehicleID ON dbo.AppVehicleAssignment (EmployeeID, VehicleID) INCLUDE (FromDateLocal, ToDateLocal);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppVehicleAssignment_VehicleID_FromDateLocal' AND object_id = OBJECT_ID(N'dbo.AppVehicleAssignment'))
    CREATE NONCLUSTERED INDEX IX_AppVehicleAssignment_VehicleID_FromDateLocal ON dbo.AppVehicleAssignment (VehicleID, FromDateLocal) INCLUDE (EmployeeID, ToDateLocal);
GO

IF OBJECT_ID(N'dbo.AppFuelStationMaster', N'U') IS NULL
CREATE TABLE dbo.AppFuelStationMaster
(
    FuelStationID  INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppFuelStationMaster PRIMARY KEY,
    StationName    NVARCHAR(200)  NOT NULL,
    Brand          NVARCHAR(50)   NULL,
    Address        NVARCHAR(500)  NULL,
    City           NVARCHAR(100)  NULL,
    Latitude       DECIMAL(9,6)   NULL,
    Longitude      DECIMAL(9,6)   NULL,
    IsActive       BIT            NOT NULL CONSTRAINT DF_AppFuelStationMaster_IsActive DEFAULT (1),
    CreatedUtc     DATETIME2(3)   NOT NULL CONSTRAINT DF_AppFuelStationMaster_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedUtc     DATETIME2(3)   NULL,
    CONSTRAINT CK_AppFuelStationMaster_LatLon CHECK ((Latitude IS NULL AND Longitude IS NULL) OR (Latitude BETWEEN -90 AND 90 AND Longitude BETWEEN -180 AND 180))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppFuelStationMaster_StationName' AND object_id = OBJECT_ID(N'dbo.AppFuelStationMaster'))
    CREATE NONCLUSTERED INDEX IX_AppFuelStationMaster_StationName ON dbo.AppFuelStationMaster (StationName) INCLUDE (Latitude, Longitude, IsActive);
GO

-- For every OCR-able field (OcrValue): <Field>Detected, <Field>Confidence, final value, <Field>Corrected,
-- <Field>CorrectionReason, <Field>Source (OcrSource 1 Device, 2 Server, 3 Manual).
IF OBJECT_ID(N'dbo.AppFuelTransaction', N'U') IS NULL
CREATE TABLE dbo.AppFuelTransaction
(
    FuelTransactionID            UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_AppFuelTransaction PRIMARY KEY NONCLUSTERED,
    RowNo                        BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT UX_AppFuelTransaction_RowNo UNIQUE CLUSTERED,
    EmployeeID                   INT              NOT NULL CONSTRAINT FK_AppFuelTransaction_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    DeviceID                     UNIQUEIDENTIFIER NOT NULL CONSTRAINT FK_AppFuelTransaction_AppDeviceRegistration REFERENCES dbo.AppDeviceRegistration (DeviceID),
    VehicleID                    INT              NULL CONSTRAINT FK_AppFuelTransaction_AppVehicleMaster REFERENCES dbo.AppVehicleMaster (VehicleID),
    FuelStationID                INT              NULL CONSTRAINT FK_AppFuelTransaction_AppFuelStationMaster REFERENCES dbo.AppFuelStationMaster (FuelStationID),
    FuelStationName              NVARCHAR(200)    NULL,
    FuelType                     TINYINT          NOT NULL,
    -- Vehicle number
    VehicleNumberDetected        NVARCHAR(50)     NULL,
    VehicleNumberConfidence      DECIMAL(5,4)     NULL,
    VehicleNumber                NVARCHAR(30)     NOT NULL,   -- final
    VehicleNumberNormalized      VARCHAR(20)      NOT NULL,
    VehicleNumberCorrected       BIT              NOT NULL CONSTRAINT DF_AppFuelTransaction_VehicleNumberCorrected DEFAULT (0),
    VehicleNumberCorrectionReason NVARCHAR(500)   NULL,
    VehicleNumberSource          TINYINT          NOT NULL CONSTRAINT DF_AppFuelTransaction_VehicleNumberSource DEFAULT (1),
    -- Odometer
    OdometerDetected             NVARCHAR(50)     NULL,
    OdometerConfidence           DECIMAL(5,4)     NULL,
    OdometerKm                   BIGINT           NOT NULL,   -- final
    OdometerCorrected            BIT              NOT NULL CONSTRAINT DF_AppFuelTransaction_OdometerCorrected DEFAULT (0),
    OdometerCorrectionReason     NVARCHAR(500)    NULL,
    OdometerSource               TINYINT          NOT NULL CONSTRAINT DF_AppFuelTransaction_OdometerSource DEFAULT (1),
    -- Rate
    RateDetected                 NVARCHAR(50)     NULL,
    RateConfidence               DECIMAL(5,4)     NULL,
    Rate                         DECIMAL(9,2)     NOT NULL,
    RateCorrected                BIT              NOT NULL CONSTRAINT DF_AppFuelTransaction_RateCorrected DEFAULT (0),
    RateCorrectionReason         NVARCHAR(500)    NULL,
    RateSource                   TINYINT          NOT NULL CONSTRAINT DF_AppFuelTransaction_RateSource DEFAULT (1),
    -- Quantity
    QuantityDetected             NVARCHAR(50)     NULL,
    QuantityConfidence           DECIMAL(5,4)     NULL,
    Quantity                     DECIMAL(9,3)     NOT NULL,
    QuantityCorrected            BIT              NOT NULL CONSTRAINT DF_AppFuelTransaction_QuantityCorrected DEFAULT (0),
    QuantityCorrectionReason     NVARCHAR(500)    NULL,
    QuantitySource               TINYINT          NOT NULL CONSTRAINT DF_AppFuelTransaction_QuantitySource DEFAULT (1),
    -- Amount
    AmountDetected               NVARCHAR(50)     NULL,
    AmountConfidence             DECIMAL(5,4)     NULL,
    Amount                       DECIMAL(12,2)    NOT NULL,
    AmountCorrected              BIT              NOT NULL CONSTRAINT DF_AppFuelTransaction_AmountCorrected DEFAULT (0),
    AmountCorrectionReason       NVARCHAR(500)    NULL,
    AmountSource                 TINYINT          NOT NULL CONSTRAINT DF_AppFuelTransaction_AmountSource DEFAULT (1),
    -- Bill number (optional)
    BillNumberDetected           NVARCHAR(100)    NULL,
    BillNumberConfidence         DECIMAL(5,4)     NULL,
    BillNumber                   NVARCHAR(50)     NULL,
    BillNumberNormalized         VARCHAR(50)      NULL,       -- upper-case alphanumerics only (duplicate-bill rule)
    BillNumberCorrected          BIT              NOT NULL CONSTRAINT DF_AppFuelTransaction_BillNumberCorrected DEFAULT (0),
    BillNumberCorrectionReason   NVARCHAR(500)    NULL,
    BillNumberSource             TINYINT          NULL,
    BillDateLocal                DATE             NULL,
    ReceiptDeferred              BIT              NOT NULL CONSTRAINT DF_AppFuelTransaction_ReceiptDeferred DEFAULT (0),
    ReceiptReceivedUtc           DATETIME2(3)     NULL,
    -- Capture context
    DeviceCaptureTimeUtc         DATETIME2(3)     NOT NULL,
    ServerReceivedUtc            DATETIME2(3)     NOT NULL CONSTRAINT DF_AppFuelTransaction_ServerReceivedUtc DEFAULT (SYSUTCDATETIME()),
    TransactionDateLocal         DATE             NOT NULL,
    Latitude                     DECIMAL(9,6)     NULL,
    Longitude                    DECIMAL(9,6)     NULL,
    AccuracyMeters               DECIMAL(8,2)     NULL,
    AltitudeMeters               DECIMAL(8,2)     NULL,
    FixTimeUtc                   DATETIME2(3)     NULL,
    LocationProvider             VARCHAR(20)      NULL,
    IsMockLocation               BIT              NULL,
    MockLocationAppDetected      BIT              NOT NULL CONSTRAINT DF_AppFuelTransaction_MockLocationAppDetected DEFAULT (0),
    DeveloperOptionsEnabled      BIT              NOT NULL CONSTRAINT DF_AppFuelTransaction_DeveloperOptionsEnabled DEFAULT (0),
    RootIndicators               BIT              NOT NULL CONSTRAINT DF_AppFuelTransaction_RootIndicators DEFAULT (0),
    IsEmulator                   BIT              NOT NULL CONSTRAINT DF_AppFuelTransaction_IsEmulator DEFAULT (0),
    AutoTimeEnabled              BIT              NOT NULL CONSTRAINT DF_AppFuelTransaction_AutoTimeEnabled DEFAULT (1),
    BatteryPercent               TINYINT          NULL,
    IsCharging                   BIT              NULL,
    NetworkType                  NVARCHAR(30)     NULL,
    CapturedOffline              BIT              NOT NULL CONSTRAINT DF_AppFuelTransaction_CapturedOffline DEFAULT (0),
    SettingsVersion              BIGINT           NOT NULL CONSTRAINT DF_AppFuelTransaction_SettingsVersion DEFAULT (0),
    ClockSkewSeconds             INT              NULL,
    -- Server computed
    PreviousFuelTransactionID    UNIQUEIDENTIFIER NULL,
    PreviousOdometerKm           BIGINT           NULL,
    DistanceSinceLastKm          BIGINT           NULL,
    EfficiencyKmPerUnit          DECIMAL(9,2)     NULL,
    ComputedAmount               DECIMAL(12,2)    NULL,       -- Rate x Quantity
    AmountDifference             DECIMAL(12,2)    NULL,
    DistanceToStationMeters      DECIMAL(10,2)    NULL,
    VerificationStatus           TINYINT          NOT NULL CONSTRAINT DF_AppFuelTransaction_VerificationStatus DEFAULT (0),
    RiskScore                    INT              NOT NULL CONSTRAINT DF_AppFuelTransaction_RiskScore DEFAULT (0),
    RiskLevel                    TINYINT          NOT NULL CONSTRAINT DF_AppFuelTransaction_RiskLevel DEFAULT (0),
    Flags                        NVARCHAR(1000)   NULL,
    ReviewedByEmployeeID         INT              NULL CONSTRAINT FK_AppFuelTransaction_AppEmployee_Reviewer REFERENCES dbo.AppEmployee (EmployeeID),
    ReviewedUtc                  DATETIME2(3)     NULL,
    ReviewerRemarks              NVARCHAR(1000)   NULL,
    UpdatedUtc                   DATETIME2(3)     NULL,
    CONSTRAINT CK_AppFuelTransaction_FuelType CHECK (FuelType BETWEEN 1 AND 3),
    CONSTRAINT CK_AppFuelTransaction_Rate CHECK (Rate > 0),
    CONSTRAINT CK_AppFuelTransaction_Quantity CHECK (Quantity > 0),
    CONSTRAINT CK_AppFuelTransaction_Amount CHECK (Amount >= 0),
    CONSTRAINT CK_AppFuelTransaction_OdometerKm CHECK (OdometerKm >= 0),
    CONSTRAINT CK_AppFuelTransaction_Sources CHECK (VehicleNumberSource BETWEEN 1 AND 3 AND OdometerSource BETWEEN 1 AND 3 AND RateSource BETWEEN 1 AND 3
                                                    AND QuantitySource BETWEEN 1 AND 3 AND AmountSource BETWEEN 1 AND 3 AND (BillNumberSource IS NULL OR BillNumberSource BETWEEN 1 AND 3)),
    CONSTRAINT CK_AppFuelTransaction_Confidences CHECK ((VehicleNumberConfidence IS NULL OR VehicleNumberConfidence BETWEEN 0 AND 1) AND (OdometerConfidence IS NULL OR OdometerConfidence BETWEEN 0 AND 1)
                                                    AND (RateConfidence IS NULL OR RateConfidence BETWEEN 0 AND 1) AND (QuantityConfidence IS NULL OR QuantityConfidence BETWEEN 0 AND 1)
                                                    AND (AmountConfidence IS NULL OR AmountConfidence BETWEEN 0 AND 1) AND (BillNumberConfidence IS NULL OR BillNumberConfidence BETWEEN 0 AND 1)),
    CONSTRAINT CK_AppFuelTransaction_VerificationStatus CHECK (VerificationStatus BETWEEN 0 AND 4),
    CONSTRAINT CK_AppFuelTransaction_RiskLevel CHECK (RiskLevel BETWEEN 0 AND 4),
    CONSTRAINT CK_AppFuelTransaction_LatLon CHECK ((Latitude IS NULL AND Longitude IS NULL) OR (Latitude BETWEEN -90 AND 90 AND Longitude BETWEEN -180 AND 180))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppFuelTransaction_VehicleID_DeviceCaptureTimeUtc' AND object_id = OBJECT_ID(N'dbo.AppFuelTransaction'))
    CREATE NONCLUSTERED INDEX IX_AppFuelTransaction_VehicleID_DeviceCaptureTimeUtc ON dbo.AppFuelTransaction (VehicleID, DeviceCaptureTimeUtc)
        INCLUDE (OdometerKm, Quantity, Amount, FuelType, VerificationStatus, EmployeeID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppFuelTransaction_VehicleNumberNormalized_DeviceCaptureTimeUtc' AND object_id = OBJECT_ID(N'dbo.AppFuelTransaction'))
    CREATE NONCLUSTERED INDEX IX_AppFuelTransaction_VehicleNumberNormalized_DeviceCaptureTimeUtc ON dbo.AppFuelTransaction (VehicleNumberNormalized, DeviceCaptureTimeUtc)
        INCLUDE (OdometerKm, Quantity, VehicleID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppFuelTransaction_BillNumberNormalized' AND object_id = OBJECT_ID(N'dbo.AppFuelTransaction'))
    CREATE NONCLUSTERED INDEX IX_AppFuelTransaction_BillNumberNormalized ON dbo.AppFuelTransaction (BillNumberNormalized)
        INCLUDE (FuelStationID, FuelStationName, EmployeeID, DeviceCaptureTimeUtc, Amount) WHERE BillNumberNormalized IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppFuelTransaction_EmployeeID_TransactionDateLocal' AND object_id = OBJECT_ID(N'dbo.AppFuelTransaction'))
    CREATE NONCLUSTERED INDEX IX_AppFuelTransaction_EmployeeID_TransactionDateLocal ON dbo.AppFuelTransaction (EmployeeID, TransactionDateLocal)
        INCLUDE (VehicleID, Amount, Quantity, VerificationStatus, RiskLevel);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppFuelTransaction_TransactionDateLocal' AND object_id = OBJECT_ID(N'dbo.AppFuelTransaction'))
    CREATE NONCLUSTERED INDEX IX_AppFuelTransaction_TransactionDateLocal ON dbo.AppFuelTransaction (TransactionDateLocal)
        INCLUDE (EmployeeID, VehicleID, Amount, Quantity, OdometerKm, EfficiencyKmPerUnit, VerificationStatus, RiskLevel);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppFuelTransaction_VerificationQueue' AND object_id = OBJECT_ID(N'dbo.AppFuelTransaction'))
    CREATE NONCLUSTERED INDEX IX_AppFuelTransaction_VerificationQueue ON dbo.AppFuelTransaction (VerificationStatus, ServerReceivedUtc)
        INCLUDE (EmployeeID, RiskLevel) WHERE VerificationStatus IN (0, 1, 3);
GO
-- Evidence-hash lookups (duplicate receipt / image reuse) use IX_AppEvidence_DeclaredSha256 and IX_AppEvidence_PerceptualHash
-- (OwnerType = 4), see vw_AppFuelEvidence.

-- FieldName: VehicleNumber|Odometer|Rate|Quantity|Amount|BillNumber|BillDate|StationName|FuelType
IF OBJECT_ID(N'dbo.AppFuelOCRResult', N'U') IS NULL
CREATE TABLE dbo.AppFuelOCRResult
(
    FuelOCRResultID   BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppFuelOCRResult PRIMARY KEY,
    FuelTransactionID UNIQUEIDENTIFIER NOT NULL CONSTRAINT FK_AppFuelOCRResult_AppFuelTransaction REFERENCES dbo.AppFuelTransaction (FuelTransactionID),
    EvidenceID        UNIQUEIDENTIFIER NULL CONSTRAINT FK_AppFuelOCRResult_AppEvidence REFERENCES dbo.AppEvidence (EvidenceID),
    FieldName         VARCHAR(30)      NOT NULL,
    Source            TINYINT          NOT NULL,   -- OcrSource
    DetectedText      NVARCHAR(200)    NULL,
    NormalizedValue   NVARCHAR(100)    NULL,
    Confidence        DECIMAL(5,4)     NULL,
    AgreesWithFinal   BIT              NULL,
    ModelName         VARCHAR(100)     NULL,       -- e.g. mlkit-text, qwen2.5vl:7b
    DurationMs        INT              NULL,
    ProcessedUtc      DATETIME2(3)     NOT NULL CONSTRAINT DF_AppFuelOCRResult_ProcessedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_AppFuelOCRResult_Source CHECK (Source BETWEEN 1 AND 3),
    CONSTRAINT CK_AppFuelOCRResult_FieldName CHECK (FieldName IN ('VehicleNumber', 'Odometer', 'Rate', 'Quantity', 'Amount', 'BillNumber', 'BillDate', 'StationName', 'FuelType')),
    CONSTRAINT CK_AppFuelOCRResult_Confidence CHECK (Confidence IS NULL OR Confidence BETWEEN 0 AND 1)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppFuelOCRResult_FuelTransactionID_FieldName' AND object_id = OBJECT_ID(N'dbo.AppFuelOCRResult'))
    CREATE NONCLUSTERED INDEX IX_AppFuelOCRResult_FuelTransactionID_FieldName ON dbo.AppFuelOCRResult (FuelTransactionID, FieldName, Source);
GO

-- CorrectionStage: Device (employee corrected OCR before submit) | Review (reviewer corrected after submit)
IF OBJECT_ID(N'dbo.AppFuelCorrectionAudit', N'U') IS NULL
CREATE TABLE dbo.AppFuelCorrectionAudit
(
    FuelCorrectionAuditID BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppFuelCorrectionAudit PRIMARY KEY,
    FuelTransactionID     UNIQUEIDENTIFIER NOT NULL CONSTRAINT FK_AppFuelCorrectionAudit_AppFuelTransaction REFERENCES dbo.AppFuelTransaction (FuelTransactionID),
    FieldName             VARCHAR(30)      NOT NULL,
    DetectedValue         NVARCHAR(200)    NULL,
    OldValue              NVARCHAR(200)    NULL,
    NewValue              NVARCHAR(200)    NULL,
    Reason                NVARCHAR(500)    NULL,
    CorrectionStage       VARCHAR(10)      NOT NULL,
    CorrectedByEmployeeID INT              NOT NULL CONSTRAINT FK_AppFuelCorrectionAudit_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    CorrectedUtc          DATETIME2(3)     NOT NULL CONSTRAINT DF_AppFuelCorrectionAudit_CorrectedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_AppFuelCorrectionAudit_CorrectionStage CHECK (CorrectionStage IN ('Device', 'Review'))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppFuelCorrectionAudit_FuelTransactionID' AND object_id = OBJECT_ID(N'dbo.AppFuelCorrectionAudit'))
    CREATE NONCLUSTERED INDEX IX_AppFuelCorrectionAudit_FuelTransactionID ON dbo.AppFuelCorrectionAudit (FuelTransactionID);
GO

-- One row per triggered fuel rule (FraudAlertDto). Flags never assert fraud.
IF OBJECT_ID(N'dbo.AppFuelFraudAlert', N'U') IS NULL
CREATE TABLE dbo.AppFuelFraudAlert
(
    FuelFraudAlertID     BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppFuelFraudAlert PRIMARY KEY,
    FuelTransactionID    UNIQUEIDENTIFIER NOT NULL CONSTRAINT FK_AppFuelFraudAlert_AppFuelTransaction REFERENCES dbo.AppFuelTransaction (FuelTransactionID),
    RuleCode             VARCHAR(50)      NOT NULL,
    Explanation          NVARCHAR(1000)   NOT NULL,
    ScoreContribution    INT              NOT NULL,
    RiskLevel            TINYINT          NOT NULL,
    Status               TINYINT          NOT NULL CONSTRAINT DF_AppFuelFraudAlert_Status DEFAULT (1),  -- AlertStatus
    RelatedFuelTransactionID UNIQUEIDENTIFIER NULL,   -- e.g. the earlier transaction with the same bill number
    CreatedUtc           DATETIME2(3)     NOT NULL CONSTRAINT DF_AppFuelFraudAlert_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    ResolvedByEmployeeID INT              NULL CONSTRAINT FK_AppFuelFraudAlert_AppEmployee REFERENCES dbo.AppEmployee (EmployeeID),
    ResolvedUtc          DATETIME2(3)     NULL,
    ResolutionRemarks    NVARCHAR(1000)   NULL,
    CONSTRAINT UX_AppFuelFraudAlert_FuelTransactionID_RuleCode UNIQUE (FuelTransactionID, RuleCode),
    CONSTRAINT CK_AppFuelFraudAlert_RiskLevel CHECK (RiskLevel BETWEEN 0 AND 4),
    CONSTRAINT CK_AppFuelFraudAlert_Status CHECK (Status BETWEEN 1 AND 4)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AppFuelFraudAlert_Status_CreatedUtc' AND object_id = OBJECT_ID(N'dbo.AppFuelFraudAlert'))
    CREATE NONCLUSTERED INDEX IX_AppFuelFraudAlert_Status_CreatedUtc ON dbo.AppFuelFraudAlert (Status, CreatedUtc) INCLUDE (FuelTransactionID, RuleCode, RiskLevel);
GO
