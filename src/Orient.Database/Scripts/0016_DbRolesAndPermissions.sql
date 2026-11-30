-- orient:run-always
-- =====================================================================================================
-- 0016_DbRolesAndPermissions.sql  —  Least-privilege database roles (no logins / users are created here;
-- see Scripts/manual/CreateLogins.sql). Executed on EVERY migrate run, because dropping/recreating a procedure
-- in a re-applied script drops its object-level DENYs.
--
--   orient_app_role     Orient.API      EXECUTE procs, SELECT, INSERT/UPDATE operational tables, DELETE outbox/tokens only
--   orient_portal_role  Orient.Admin    app role + master data maintenance + settings (via proc)
--   orient_worker_role  Orient.Workers  verification/alerts/OCR updates + retention procedures
--   orient_report_role  BI / reporting  SELECT (no secrets) + report procedures
-- Everyone: DENY INSERT/UPDATE/DELETE on AppAuditLog (append only via usp_AppAuditLog_Insert) and on
-- AppSettings* (change only via usp_AppSettings_Set). Procedures still work through ownership chaining (all objects owned by dbo).
-- =====================================================================================================

-- Procedures/views/filtered indexes require these; set explicitly so the script is safe in sqlcmd/SSMS too.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF DATABASE_PRINCIPAL_ID(N'orient_app_role') IS NULL    CREATE ROLE orient_app_role AUTHORIZATION dbo;
IF DATABASE_PRINCIPAL_ID(N'orient_portal_role') IS NULL CREATE ROLE orient_portal_role AUTHORIZATION dbo;
IF DATABASE_PRINCIPAL_ID(N'orient_worker_role') IS NULL CREATE ROLE orient_worker_role AUTHORIZATION dbo;
IF DATABASE_PRINCIPAL_ID(N'orient_report_role') IS NULL CREATE ROLE orient_report_role AUTHORIZATION dbo;
GO

-- ---------------------------------------------------------------- orient_app_role (API)
GRANT EXECUTE ON SCHEMA::dbo TO orient_app_role;
GRANT SELECT  ON SCHEMA::dbo TO orient_app_role;
GRANT EXECUTE ON TYPE::dbo.GpsPointTableType TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppAttendance             TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppAttendanceCorrection   TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppDutySession            TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppEvidence               TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppVerificationResult     TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppVisitAssignment        TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppVisitMaster            TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppVisitActivity          TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppVisitChecklistResult   TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppVisitFollowUp          TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppVisitApproval          TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppPartyMaster            TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppFuelTransaction        TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppFuelOCRResult          TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppFuelCorrectionAudit    TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppFuelFraudAlert         TO orient_app_role;
GRANT UPDATE         ON dbo.AppVehicleMaster          TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppDeviceRegistration     TO orient_app_role;
GRANT UPDATE         ON dbo.AppEmployee               TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppUserCredential         TO orient_app_role;
GRANT INSERT         ON dbo.AppPasswordHistory        TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppPasswordResetRequest   TO orient_app_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppRefreshToken   TO orient_app_role;
GRANT INSERT         ON dbo.AppLoginAudit             TO orient_app_role;
GRANT INSERT         ON dbo.AppSecurityEvent          TO orient_app_role;
GRANT INSERT         ON dbo.AppDataAccessLog          TO orient_app_role;
GRANT INSERT         ON dbo.AppSyncAudit              TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppActivityTimeline       TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppNotification           TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppAlert                  TO orient_app_role;
GRANT INSERT         ON dbo.AppApprovalHistory        TO orient_app_role;
GRANT INSERT, UPDATE ON dbo.AppGeoEvent               TO orient_app_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppEmailOutbox    TO orient_app_role;
GO

-- ---------------------------------------------------------------- orient_portal_role (Admin portal)
GRANT EXECUTE ON SCHEMA::dbo TO orient_portal_role;
GRANT SELECT  ON SCHEMA::dbo TO orient_portal_role;
GRANT EXECUTE ON TYPE::dbo.GpsPointTableType TO orient_portal_role;
-- operational (same as API)
GRANT INSERT, UPDATE ON dbo.AppAttendance             TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppAttendanceCorrection   TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppDutySession            TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppEvidence               TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppVerificationResult     TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppVisitAssignment        TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppVisitMaster            TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppVisitFollowUp          TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppVisitApproval          TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppFuelTransaction        TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppFuelOCRResult          TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppFuelCorrectionAudit    TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppFuelFraudAlert         TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppDeviceRegistration     TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppUserCredential         TO orient_portal_role;
GRANT INSERT         ON dbo.AppPasswordHistory        TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppPasswordResetRequest   TO orient_portal_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppRefreshToken   TO orient_portal_role;
GRANT INSERT         ON dbo.AppLoginAudit             TO orient_portal_role;
GRANT INSERT         ON dbo.AppSecurityEvent          TO orient_portal_role;
GRANT INSERT         ON dbo.AppDataAccessLog          TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppActivityTimeline       TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppNotification           TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppAlert                  TO orient_portal_role;
GRANT INSERT         ON dbo.AppApprovalHistory        TO orient_portal_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppEmailOutbox    TO orient_portal_role;
-- master data maintenance
GRANT INSERT, UPDATE ON dbo.AppCompanyProfile         TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppDepartment             TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppReportingLocation      TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppEmployee               TO orient_portal_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppEmployeeLocation TO orient_portal_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppEmployeeAttendanceCategory TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppRole                   TO orient_portal_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppRolePermission TO orient_portal_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppUserRole       TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppVisitTypeMaster        TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppVisitPurposeMaster     TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppPartyMaster            TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppVehicleMaster          TO orient_portal_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppVehicleAssignment TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppFuelStationMaster      TO orient_portal_role;
GRANT INSERT, UPDATE ON dbo.AppAppRelease             TO orient_portal_role;
-- Fuel capture workflow config (dynamic wizard; edited in the portal, version bumped on save)
GRANT INSERT, UPDATE, DELETE ON dbo.AppFuelCaptureStepConfig TO orient_portal_role;
GRANT UPDATE                 ON dbo.AppFuelCaptureWorkflowVersion TO orient_portal_role;
GO

-- ---------------------------------------------------------------- orient_worker_role (Windows service)
GRANT EXECUTE ON SCHEMA::dbo TO orient_worker_role;
GRANT SELECT  ON SCHEMA::dbo TO orient_worker_role;
GRANT INSERT, UPDATE ON dbo.AppAttendance             TO orient_worker_role;
GRANT UPDATE         ON dbo.AppDutySession            TO orient_worker_role;
GRANT UPDATE         ON dbo.AppEvidence               TO orient_worker_role;
GRANT INSERT, UPDATE ON dbo.AppVerificationResult     TO orient_worker_role;
GRANT UPDATE         ON dbo.AppVisitAssignment        TO orient_worker_role;
GRANT UPDATE         ON dbo.AppVisitMaster            TO orient_worker_role;
GRANT UPDATE         ON dbo.AppFuelTransaction        TO orient_worker_role;
GRANT INSERT, UPDATE ON dbo.AppFuelOCRResult          TO orient_worker_role;
GRANT INSERT, UPDATE ON dbo.AppFuelFraudAlert         TO orient_worker_role;
GRANT UPDATE         ON dbo.AppVehicleMaster          TO orient_worker_role;
GRANT INSERT         ON dbo.AppSecurityEvent          TO orient_worker_role;
GRANT INSERT, UPDATE ON dbo.AppActivityTimeline       TO orient_worker_role;
GRANT INSERT, UPDATE ON dbo.AppNotification           TO orient_worker_role;
GRANT INSERT, UPDATE ON dbo.AppAlert                  TO orient_worker_role;
GRANT INSERT, UPDATE ON dbo.AppGeoEvent               TO orient_worker_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppEmailOutbox    TO orient_worker_role;
DENY SELECT ON dbo.AppUserCredential  TO orient_worker_role;
DENY SELECT ON dbo.AppPasswordHistory TO orient_worker_role;
DENY SELECT ON dbo.AppRefreshToken    TO orient_worker_role;
GO

-- ---------------------------------------------------------------- orient_report_role (read only, no secrets)
GRANT SELECT ON SCHEMA::dbo TO orient_report_role;
DENY SELECT ON dbo.AppUserCredential       TO orient_report_role;
DENY SELECT ON dbo.AppPasswordHistory      TO orient_report_role;
DENY SELECT ON dbo.AppPasswordResetRequest TO orient_report_role;
DENY SELECT ON dbo.AppRefreshToken         TO orient_report_role;
GRANT EXECUTE ON dbo.usp_Report_DailyAttendance   TO orient_report_role;
GRANT EXECUTE ON dbo.usp_Report_MissingAttendance TO orient_report_role;
GRANT EXECUTE ON dbo.usp_Report_FuelByVehicle     TO orient_report_role;
GRANT EXECUTE ON dbo.usp_Report_VisitSummary      TO orient_report_role;
GRANT EXECUTE ON dbo.usp_Report_GpsGaps           TO orient_report_role;
GRANT EXECUTE ON dbo.usp_Report_SyncHealth        TO orient_report_role;
GRANT EXECUTE ON dbo.usp_Dashboard_Kpis           TO orient_report_role;
GRANT EXECUTE ON dbo.usp_AppAuditLog_VerifyChain  TO orient_report_role;
GO

-- ---------------------------------------------------------------- Denies common to all roles
-- Retention procedures: worker only
DENY EXECUTE ON dbo.usp_Retention_ArchiveGps              TO orient_app_role, orient_portal_role, orient_report_role;
DENY EXECUTE ON dbo.usp_Retention_PurgeGpsArchive         TO orient_app_role, orient_portal_role, orient_report_role;
DENY EXECUTE ON dbo.usp_Retention_MarkEvidenceForDeletion TO orient_app_role, orient_portal_role, orient_report_role;
DENY EXECUTE ON dbo.usp_Retention_ConfirmEvidenceDeleted  TO orient_app_role, orient_portal_role, orient_report_role;
DENY EXECUTE ON dbo.usp_Retention_PurgeExpiredTokens      TO orient_app_role, orient_portal_role, orient_report_role;
DENY EXECUTE ON dbo.usp_Retention_PurgeOperationalLogs    TO orient_app_role, orient_portal_role, orient_report_role;
-- Settings are changed only from the portal
DENY EXECUTE ON dbo.usp_AppSettings_Set TO orient_app_role, orient_worker_role, orient_report_role;
-- Audit log: append-only through usp_AppAuditLog_Insert
DENY INSERT, UPDATE, DELETE ON dbo.AppAuditLog TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
-- Settings tables: only through usp_AppSettings_Set
DENY INSERT, UPDATE, DELETE ON dbo.AppSettings        TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
DENY INSERT, UPDATE, DELETE ON dbo.AppSettingsVersion TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
DENY INSERT, UPDATE, DELETE ON dbo.AppSettingsHistory TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
-- GPS tables: only through usp_AppEmployeeGPSLog_InsertBatch / retention procedures
DENY INSERT, UPDATE, DELETE ON dbo.AppEmployeeGPSLog       TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
DENY INSERT, UPDATE, DELETE ON dbo.AppEmployeeLastLocation TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
DENY INSERT, UPDATE, DELETE ON dbo.AppGPSUploadBatch       TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
-- Migration bookkeeping
DENY INSERT, UPDATE, DELETE ON dbo.AppSchemaVersion TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
-- Archive schema: no direct access (retention procedures use ownership chaining)
DENY SELECT, INSERT, UPDATE, DELETE ON SCHEMA::archive TO orient_app_role, orient_portal_role, orient_report_role;
GO
