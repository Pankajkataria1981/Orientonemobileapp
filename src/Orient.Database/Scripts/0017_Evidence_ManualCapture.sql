-- =====================================================================================================
-- 0017_Evidence_ManualCapture.sql  —  EvidenceRef.ManualCapture (Orient.Contracts, additive)
-- Table script (apply once). SQL Server 2014 (compatibility level 120). Idempotent.
-- ManualCapture: 1 = the photo was taken with the manual shutter (no automatic face/document detection);
-- NULL = not reported by the device. Used by the verification engine as a low-score review flag.
-- =====================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF COL_LENGTH(N'dbo.AppEvidence', N'ManualCapture') IS NULL
    ALTER TABLE dbo.AppEvidence ADD ManualCapture BIT NULL;
GO
