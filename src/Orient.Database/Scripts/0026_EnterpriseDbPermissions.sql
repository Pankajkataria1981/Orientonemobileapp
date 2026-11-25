-- orient:run-always
-- =====================================================================================================
-- 0026_EnterpriseDbPermissions.sql  —  GRANT / DENY for the enterprise-module objects (0019-0025).
-- Executed on EVERY migrate run (after 0016, which re-asserts the base grants), because dropping/recreating a module
-- drops its object-level permissions and because 0016 re-grants table-level UPDATE on AppEmployee every run.
-- Roles (created in 0016): orient_app_role (API), orient_portal_role (portal), orient_worker_role (Workers),
-- orient_report_role (BI/reporting). Design §11 calls the API role "orient_api_role"; the existing name orient_app_role is kept.
-- Rules:
--   * Append-only tables: no UPDATE/DELETE for anyone (AppAuditEvent: no direct INSERT either — usp_AppAuditEvent_Insert).
--   * Report role must not read salary verification audit, access grants (token hashes), card numbers / DOB
--     (column-level DENY on AppEmployee.CardNumber / DateOfBirthLocal and on file names / card refs of salary tables).
--   * CardNumber / DateOfBirthLocal are written only by the portal (DENY UPDATE on those columns to API and worker).
--   * New retention procedures: worker only.
-- =====================================================================================================
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO

IF DATABASE_PRINCIPAL_ID(N'orient_app_role') IS NULL    CREATE ROLE orient_app_role AUTHORIZATION dbo;
IF DATABASE_PRINCIPAL_ID(N'orient_portal_role') IS NULL CREATE ROLE orient_portal_role AUTHORIZATION dbo;
IF DATABASE_PRINCIPAL_ID(N'orient_worker_role') IS NULL CREATE ROLE orient_worker_role AUTHORIZATION dbo;
IF DATABASE_PRINCIPAL_ID(N'orient_report_role') IS NULL CREATE ROLE orient_report_role AUTHORIZATION dbo;
GO

-- ---------------------------------------------------------------- orient_app_role (API)  — SELECT/EXECUTE on schema dbo come from 0016
-- access management endpoints (access.manage / role.manage)
GRANT INSERT, UPDATE, DELETE ON dbo.AppUserPermissionOverride TO orient_app_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppUserDataScope          TO orient_app_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppUserScopeAssignment    TO orient_app_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppUserRole               TO orient_app_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppRolePermission         TO orient_app_role;
GRANT INSERT, UPDATE         ON dbo.AppDevicePermissionSnapshot TO orient_app_role;
-- device security / alerts
GRANT INSERT                 ON dbo.AppConnectivityEvent      TO orient_app_role;
GRANT INSERT                 ON dbo.AppGPSIntegrityEvent      TO orient_app_role;
GRANT INSERT                 ON dbo.AppDeviceSecurityEvent    TO orient_app_role;
GRANT INSERT                 ON dbo.AppAlertResolution        TO orient_app_role;
-- leave
GRANT INSERT, UPDATE         ON dbo.AppLeaveRequest           TO orient_app_role;
GRANT INSERT                 ON dbo.AppLeaveApproval          TO orient_app_role;
GRANT INSERT                 ON dbo.AppLeaveBalanceLedger     TO orient_app_role;
GRANT INSERT, UPDATE         ON dbo.AppLeaveAttachment        TO orient_app_role;
GRANT INSERT                 ON dbo.AppLeaveAudit             TO orient_app_role;
-- salary slips
GRANT UPDATE                 ON dbo.AppSalarySlip             TO orient_app_role;   -- FileStatus Damaged
GRANT INSERT                 ON dbo.AppSalarySlipVerificationAudit TO orient_app_role;
GRANT INSERT, UPDATE         ON dbo.AppSalarySlipAccessGrant  TO orient_app_role;
GRANT INSERT                 ON dbo.AppSalarySlipAccessAudit  TO orient_app_role;
-- broadcast
GRANT INSERT, UPDATE         ON dbo.AppBroadcastMaster        TO orient_app_role;
GRANT INSERT                 ON dbo.AppBroadcastRecipient     TO orient_app_role;
GRANT INSERT, UPDATE         ON dbo.AppBroadcastDelivery      TO orient_app_role;
GRANT INSERT                 ON dbo.AppBroadcastReadReceipt   TO orient_app_role;
GRANT INSERT                 ON dbo.AppBroadcastAcknowledgment TO orient_app_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppBroadcastGroup         TO orient_app_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppBroadcastGroupMember   TO orient_app_role;
GO

-- ---------------------------------------------------------------- orient_portal_role (Admin portal)
GRANT INSERT, UPDATE         ON dbo.AppUnit                   TO orient_portal_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppUserPermissionOverride TO orient_portal_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppUserDataScope          TO orient_portal_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppUserScopeAssignment    TO orient_portal_role;
GRANT INSERT, UPDATE         ON dbo.AppDevicePermissionSnapshot TO orient_portal_role;
GRANT INSERT                 ON dbo.AppConnectivityEvent      TO orient_portal_role;
GRANT INSERT                 ON dbo.AppGPSIntegrityEvent      TO orient_portal_role;
GRANT INSERT                 ON dbo.AppDeviceSecurityEvent    TO orient_portal_role;
GRANT INSERT                 ON dbo.AppAlertResolution        TO orient_portal_role;
-- leave masters + operations
GRANT INSERT, UPDATE         ON dbo.AppLeaveTypeMaster        TO orient_portal_role;
GRANT INSERT, UPDATE         ON dbo.AppLeavePurposeMaster     TO orient_portal_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppLeaveEligibility       TO orient_portal_role;
GRANT INSERT, UPDATE         ON dbo.AppLeavePolicy            TO orient_portal_role;
GRANT INSERT, UPDATE         ON dbo.AppHolidayCalendar        TO orient_portal_role;
GRANT INSERT, UPDATE         ON dbo.AppLeaveApprovalHierarchy TO orient_portal_role;
GRANT INSERT, UPDATE         ON dbo.AppLeaveBalance           TO orient_portal_role;
GRANT INSERT                 ON dbo.AppLeaveBalanceLedger     TO orient_portal_role;
GRANT INSERT, UPDATE         ON dbo.AppLeaveRequest           TO orient_portal_role;
GRANT INSERT                 ON dbo.AppLeaveApproval          TO orient_portal_role;
GRANT INSERT, UPDATE         ON dbo.AppLeaveAttachment        TO orient_portal_role;
GRANT INSERT                 ON dbo.AppLeaveAudit             TO orient_portal_role;
-- salary slips
GRANT INSERT, UPDATE         ON dbo.AppSalarySlip             TO orient_portal_role;
GRANT INSERT, UPDATE         ON dbo.AppSalarySlipFileVersion  TO orient_portal_role;
GRANT INSERT, UPDATE         ON dbo.AppSalarySlipImportBatch  TO orient_portal_role;
GRANT INSERT                 ON dbo.AppSalarySlipImportItem   TO orient_portal_role;
GRANT UPDATE                 ON dbo.AppSalarySlipAccessGrant  TO orient_portal_role;   -- revoke
GRANT INSERT                 ON dbo.AppSalarySlipAccessAudit  TO orient_portal_role;
-- broadcast
GRANT INSERT, UPDATE         ON dbo.AppBroadcastCategory      TO orient_portal_role;
GRANT INSERT, UPDATE         ON dbo.AppBroadcastMaster        TO orient_portal_role;
GRANT INSERT                 ON dbo.AppBroadcastRecipient     TO orient_portal_role;
GRANT INSERT, UPDATE         ON dbo.AppBroadcastDelivery      TO orient_portal_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppBroadcastGroup         TO orient_portal_role;
GRANT INSERT, UPDATE, DELETE ON dbo.AppBroadcastGroupMember   TO orient_portal_role;
GO

-- ---------------------------------------------------------------- orient_worker_role (Windows service)
GRANT INSERT                 ON dbo.AppConnectivityEvent      TO orient_worker_role;
GRANT INSERT                 ON dbo.AppGPSIntegrityEvent      TO orient_worker_role;   -- Source 'S'
GRANT INSERT                 ON dbo.AppAlertResolution        TO orient_worker_role;
GRANT UPDATE                 ON dbo.AppBroadcastMaster        TO orient_worker_role;   -- Sending / Sent / Expired
GRANT INSERT                 ON dbo.AppBroadcastRecipient     TO orient_worker_role;
GRANT INSERT, UPDATE         ON dbo.AppBroadcastDelivery      TO orient_worker_role;
GRANT INSERT                 ON dbo.AppLeaveAudit             TO orient_worker_role;
DENY SELECT ON dbo.AppSalarySlipAccessGrant       TO orient_worker_role;
DENY SELECT ON dbo.AppSalarySlipVerificationAudit TO orient_worker_role;
GO

-- ---------------------------------------------------------------- orient_report_role (read only, no secrets)
DENY SELECT ON dbo.AppSalarySlipVerificationAudit TO orient_report_role;
DENY SELECT ON dbo.AppSalarySlipAccessGrant       TO orient_report_role;
DENY SELECT ON dbo.AppDevicePermissionSnapshot    TO orient_report_role;
DENY SELECT ON dbo.AppEmployee (CardNumber, DateOfBirthLocal) TO orient_report_role;
DENY SELECT ON dbo.AppSalarySlip (CardNumberRef)              TO orient_report_role;
DENY SELECT ON dbo.AppSalarySlipImportItem (FileName)         TO orient_report_role;
DENY SELECT ON dbo.AppSalarySlipFileVersion (FileReference)   TO orient_report_role;
GRANT EXECUTE ON dbo.usp_AppAuditEvent_Verify      TO orient_report_role;
GRANT EXECUTE ON dbo.usp_Report_SalarySlipMissing  TO orient_report_role;
GO

-- ---------------------------------------------------------------- Denies common to all roles
-- HR identifiers: portal only
DENY UPDATE ON dbo.AppEmployee (CardNumber, DateOfBirthLocal) TO orient_app_role, orient_worker_role, orient_report_role;
-- Central audit: only through usp_AppAuditEvent_Insert / retention
DENY INSERT, UPDATE, DELETE ON dbo.AppAuditEvent             TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
DENY INSERT, UPDATE, DELETE ON dbo.AppAuditEventHead         TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
DENY INSERT, UPDATE, DELETE ON dbo.AppAuditArchiveCheckpoint TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
-- Append-only history / evidence tables
DENY UPDATE, DELETE ON dbo.AppAlertResolution             TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
DENY UPDATE, DELETE ON dbo.AppLeaveAudit                  TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
DENY UPDATE, DELETE ON dbo.AppLeaveApproval               TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
DENY UPDATE, DELETE ON dbo.AppLeaveBalanceLedger          TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
DENY UPDATE, DELETE ON dbo.AppSalarySlipVerificationAudit TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
DENY UPDATE, DELETE ON dbo.AppSalarySlipAccessAudit       TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
DENY UPDATE, DELETE ON dbo.AppConnectivityEvent           TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
DENY UPDATE, DELETE ON dbo.AppGPSIntegrityEvent           TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
DENY UPDATE, DELETE ON dbo.AppDeviceSecurityEvent         TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
DENY UPDATE, DELETE ON dbo.AppBroadcastReadReceipt        TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
DENY UPDATE, DELETE ON dbo.AppBroadcastAcknowledgment     TO orient_app_role, orient_portal_role, orient_worker_role, orient_report_role;
-- New retention procedures: worker only
DENY EXECUTE ON dbo.usp_Retention_ArchiveAuditEvents  TO orient_app_role, orient_portal_role, orient_report_role;
DENY EXECUTE ON dbo.usp_Retention_ArchiveDeviceEvents TO orient_app_role, orient_portal_role, orient_report_role;
DENY EXECUTE ON dbo.usp_Retention_PurgeBroadcasts     TO orient_app_role, orient_portal_role, orient_report_role;
-- Archive schema: no direct access for anyone (0016 denies app/portal/report; the worker uses the procedures)
DENY SELECT, INSERT, UPDATE, DELETE ON SCHEMA::archive TO orient_worker_role;
GO
