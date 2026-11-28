-- =====================================================================================================
-- 0031_VehicleBiFuel.sql  —  bi-fuel vehicle master
-- SQL Server 2014 (compatibility level 120). Idempotent, safe to re-run.
--
-- A vehicle may run on more than one fuel type (Petrol + CNG); Diesel is single-fuel only and never combined.
-- Adds AppVehicleMaster.AllowedFuelTypes as a bit set (Petrol=1, Diesel=2, CNG=4 — the Orient.Domain FuelTypeSet
-- flags, distinct from the ordinal FuelType 1/2/3). The scalar FuelType column stays as the vehicle's primary /
-- default type (reports and the ISNULL(v.FuelType, ...) fallback in 0012 are unchanged); AllowedFuelTypes is the
-- set the mobile fuel entry and the fuel-type-mismatch rule check against. Existing rows are backfilled to the
-- single bit of their current FuelType.
-- =====================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

-- 1. Column (default 0 = "not set"; backfilled below before the CHECK is added).
IF COL_LENGTH(N'dbo.AppVehicleMaster', N'AllowedFuelTypes') IS NULL
    ALTER TABLE dbo.AppVehicleMaster
        ADD AllowedFuelTypes TINYINT NOT NULL CONSTRAINT DF_AppVehicleMaster_AllowedFuelTypes DEFAULT (0);
GO

-- 2. Backfill from the existing primary FuelType (ordinal -> bit): Petrol 1->1, Diesel 2->2, CNG 3->4.
UPDATE dbo.AppVehicleMaster
SET AllowedFuelTypes = CASE FuelType WHEN 1 THEN 1 WHEN 2 THEN 2 WHEN 3 THEN 4 ELSE 0 END
WHERE AllowedFuelTypes = 0;
GO

-- 3. Validity: at least one bit, within 1..7, and Diesel (bit 2) never combined with another type.
IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_AppVehicleMaster_AllowedFuelTypes'
               AND parent_object_id = OBJECT_ID(N'dbo.AppVehicleMaster'))
    ALTER TABLE dbo.AppVehicleMaster WITH CHECK
        ADD CONSTRAINT CK_AppVehicleMaster_AllowedFuelTypes
        CHECK (AllowedFuelTypes BETWEEN 1 AND 7 AND (AllowedFuelTypes & 2 = 0 OR AllowedFuelTypes = 2));
GO
