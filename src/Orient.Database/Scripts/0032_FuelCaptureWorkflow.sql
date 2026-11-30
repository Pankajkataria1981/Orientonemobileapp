-- =====================================================================================================
-- 0032_FuelCaptureWorkflow.sql  —  server-configurable fuel capture workflow
-- SQL Server 2014 (compatibility level 120). Idempotent, safe to re-run.
--
-- Lets HO configure the fuel wizard's capture steps (enable/disable, order, mandatory/optional) from the Admin
-- portal, scoped Global / Role / User, with User overriding Role overriding Global. The phone pulls the EFFECTIVE
-- ordered step list (resolved server-side in Orient.Infrastructure.Services.FuelWorkflowProvider) and follows it
-- with no app update. Config is relational (no T-SQL JSON — compat 120). Changes are audited via the portal's
-- hash-chained audit (PortalAudit); AppFuelCaptureWorkflowVersion is the client cache-buster.
--
-- Also registers the new EvidenceKind.FuelPumpBefore (26): an optional "pump before refuelling" photo kept as
-- evidence only (no OCR / fraud). The existing single pump photo (FuelPumpDisplay=22) remains the "after" / OCR source.
-- =====================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- ------------------------------------------------------------------------------------------------------
-- 1. Step catalog. One row per possible capture step; seeds the system defaults.
-- ------------------------------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.AppFuelCaptureStep', N'U') IS NULL
CREATE TABLE dbo.AppFuelCaptureStep
(
    StepID           INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppFuelCaptureStep PRIMARY KEY,
    StepCode         VARCHAR(40)   NOT NULL,
    DisplayName      NVARCHAR(60)  NOT NULL,
    DisplayNameHindi NVARCHAR(60)  NULL,
    EvidenceKind     VARCHAR(40)   NOT NULL,   -- matches Orient.Domain.EvidenceKind name
    DefaultEnabled   BIT           NOT NULL,
    DefaultRequired  BIT           NOT NULL,
    DefaultSortOrder INT           NOT NULL,
    CanDisable       BIT           NOT NULL CONSTRAINT DF_AppFuelCaptureStep_CanDisable DEFAULT (1),
    IsSystem         BIT           NOT NULL CONSTRAINT DF_AppFuelCaptureStep_IsSystem DEFAULT (1),
    CONSTRAINT UX_AppFuelCaptureStep_StepCode UNIQUE (StepCode)
);
GO

-- Seed the six system steps (insert-if-missing; never clobbers admin-tuned catalog rows on re-run).
-- Selfie DefaultRequired = 1 to preserve today's RequireFuelSelfie=true behavior.
INSERT INTO dbo.AppFuelCaptureStep (StepCode, DisplayName, DisplayNameHindi, EvidenceKind, DefaultEnabled, DefaultRequired, DefaultSortOrder, CanDisable)
SELECT v.StepCode, v.DisplayName, v.DisplayNameHindi, v.EvidenceKind, v.DefaultEnabled, v.DefaultRequired, v.DefaultSortOrder, v.CanDisable
FROM (VALUES
    ('Plate',      N'Vehicle Number Plate',        N'वाहन नंबर प्लेट',        'FuelNumberPlate', 1, 1, 1, 0),
    ('PumpBefore', N'Fuel Pump (Before)',          N'फ्यूल पंप (पहले)',       'FuelPumpBefore',  1, 0, 2, 1),
    ('PumpAfter',  N'Fuel Pump (After)',           N'फ्यूल पंप (बाद में)',    'FuelPumpDisplay', 1, 1, 3, 1),
    ('Odometer',   N'Odometer',                    N'ओडोमीटर',               'FuelOdometer',    1, 1, 4, 1),
    ('Receipt',    N'Fuel Bill / Receipt',         N'फ्यूल बिल / रसीद',       'FuelReceiptPhoto',1, 1, 5, 1),
    ('Selfie',     N'Selfie',                      N'सेल्फी',                 'FuelSelfie',      1, 1, 6, 1)
) AS v (StepCode, DisplayName, DisplayNameHindi, EvidenceKind, DefaultEnabled, DefaultRequired, DefaultSortOrder, CanDisable)
WHERE NOT EXISTS (SELECT 1 FROM dbo.AppFuelCaptureStep s WHERE s.StepCode = v.StepCode);
GO

-- ------------------------------------------------------------------------------------------------------
-- 2. Scoped overrides. A NULL attribute = "inherit from the next-broader scope".
--    ScopeType Global (ScopeID NULL) | Role (ScopeID = RoleID) | User (ScopeID = EmployeeID).
-- ------------------------------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.AppFuelCaptureStepConfig', N'U') IS NULL
CREATE TABLE dbo.AppFuelCaptureStepConfig
(
    ConfigID            INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppFuelCaptureStepConfig PRIMARY KEY,
    StepID              INT          NOT NULL CONSTRAINT FK_AppFuelCaptureStepConfig_Step REFERENCES dbo.AppFuelCaptureStep (StepID),
    ScopeType           VARCHAR(20)  NOT NULL,
    ScopeID             INT          NULL,
    Enabled             BIT          NULL,
    Required            BIT          NULL,
    SortOrder           INT          NULL,
    UpdatedUtc          DATETIME2(3) NOT NULL CONSTRAINT DF_AppFuelCaptureStepConfig_UpdatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedByEmployeeID INT          NULL,
    CONSTRAINT CK_AppFuelCaptureStepConfig_ScopeType CHECK (ScopeType IN ('Global', 'Role', 'User')),
    CONSTRAINT CK_AppFuelCaptureStepConfig_ScopeID CHECK ((ScopeType = 'Global' AND ScopeID IS NULL) OR (ScopeType <> 'Global' AND ScopeID IS NOT NULL))
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_AppFuelCaptureStepConfig_Step_Scope' AND object_id = OBJECT_ID(N'dbo.AppFuelCaptureStepConfig'))
    CREATE UNIQUE NONCLUSTERED INDEX UX_AppFuelCaptureStepConfig_Step_Scope ON dbo.AppFuelCaptureStepConfig (StepID, ScopeType, ScopeID);
GO

-- ------------------------------------------------------------------------------------------------------
-- 3. Monotonic version row (client cache-buster; mirror of AppSettingsVersion). Bumped by every config write.
-- ------------------------------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.AppFuelCaptureWorkflowVersion', N'U') IS NULL
CREATE TABLE dbo.AppFuelCaptureWorkflowVersion
(
    WorkflowVersionID TINYINT      NOT NULL CONSTRAINT PK_AppFuelCaptureWorkflowVersion PRIMARY KEY CONSTRAINT DF_AppFuelCaptureWorkflowVersion_Id DEFAULT (1),
    Version           BIGINT       NOT NULL,
    UpdatedUtc        DATETIME2(3) NOT NULL CONSTRAINT DF_AppFuelCaptureWorkflowVersion_UpdatedUtc DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_AppFuelCaptureWorkflowVersion_SingleRow CHECK (WorkflowVersionID = 1),
    CONSTRAINT CK_AppFuelCaptureWorkflowVersion_Version CHECK (Version >= 1)
);
GO
IF NOT EXISTS (SELECT 1 FROM dbo.AppFuelCaptureWorkflowVersion WHERE WorkflowVersionID = 1)
    INSERT INTO dbo.AppFuelCaptureWorkflowVersion (WorkflowVersionID, Version) VALUES (1, 1);
GO

-- ------------------------------------------------------------------------------------------------------
-- 4. Register EvidenceKind.FuelPumpBefore (26) by widening the AppEvidence.Kind check (defined in 0002).
--    Never edit the applied 0002 script — drop & re-add the constraint here.
-- ------------------------------------------------------------------------------------------------------
IF EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_AppEvidence_Kind' AND parent_object_id = OBJECT_ID(N'dbo.AppEvidence'))
    ALTER TABLE dbo.AppEvidence DROP CONSTRAINT CK_AppEvidence_Kind;
GO
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_AppEvidence_Kind' AND parent_object_id = OBJECT_ID(N'dbo.AppEvidence'))
    ALTER TABLE dbo.AppEvidence WITH CHECK
        ADD CONSTRAINT CK_AppEvidence_Kind CHECK (Kind IN (1, 2, 10, 11, 12, 13, 14, 20, 21, 22, 23, 24, 25, 26));
GO

-- ------------------------------------------------------------------------------------------------------
-- 5. New employee-visible setting: camera zoom toggle (phones read it via the settings sync; default on).
-- ------------------------------------------------------------------------------------------------------
IF NOT EXISTS (SELECT 1 FROM dbo.AppSettings WHERE SettingKey = 'EnableCaptureZoom' AND ScopeType = 'Global')
    INSERT dbo.AppSettings (SettingKey, ScopeType, ScopeID, SettingValue, DataType, Category, IsEmployeeVisible, Description)
    VALUES ('EnableCaptureZoom', 'Global', NULL, N'true', 'bool', 'Evidence', 1, N'Allow pinch / slider zoom during photo capture');
GO
