namespace Orient.Contracts;

/// <summary>
/// All REST routes, relative to the API base URL (e.g. https://172.16.26.105:5443/).
/// Versioned under api/v1. Mobile and server MUST use these constants.
/// </summary>
public static class ApiRoutes
{
    public const string Base = "api/v1";

    public static class Auth
    {
        public const string Login = Base + "/auth/login";
        public const string Refresh = Base + "/auth/refresh";
        public const string Logout = Base + "/auth/logout";
        public const string ChangePassword = Base + "/auth/change-password";
        public const string ForgotPassword = Base + "/auth/forgot-password";
        public const string RegisterDevice = Base + "/auth/register-device";
        public const string Me = Base + "/auth/me";
    }

    public static class Settings
    {
        public const string Get = Base + "/settings";                 // GET ?knownVersion=
        public const string Company = Base + "/settings/company";     // GET company profile (anonymous allowed)
        public const string CompanyLogo = Base + "/settings/company/logo"; // GET logo image (anonymous allowed)
    }

    public static class AppUpdate
    {
        public const string Latest = Base + "/app/latest";            // GET ?platform=android&versionCode=
        public const string Download = Base + "/app/download/{releaseId}"; // GET APK (authorised or anonymous by policy)
    }

    public static class Attendance
    {
        public const string Mark = Base + "/attendance";              // POST AttendanceSubmitRequest (idempotent by AttendanceId)
        public const string Mine = Base + "/attendance/mine";         // GET ?fromUtc&toUtc
        public const string Verify = Base + "/attendance/{id}/verify"; // POST ReviewDecisionRequest (admin)
    }

    public static class Duty
    {
        public const string Start = Base + "/duty/start";             // POST DutyStartRequest (idempotent by DutySessionId)
        public const string End = Base + "/duty/end";                 // POST DutyEndRequest
        public const string Current = Base + "/duty/current";         // GET
    }

    public static class Tracking
    {
        public const string GpsBatch = Base + "/tracking/gps-batch";  // POST GpsBatchRequest
        public const string Latest = Base + "/tracking/latest";       // GET live positions (admin, scoped)
        public const string Route = Base + "/tracking/route";         // GET ?employeeId&fromUtc&toUtc (admin, scoped)
        public const string Status = Base + "/tracking/status";       // GET my tracking status
    }

    public static class Visits
    {
        public const string Create = Base + "/visits";                // POST VisitCreateRequest (idempotent by VisitId)
        public const string CheckIn = Base + "/visits/{visitId}/check-in";   // POST VisitCheckInRequest
        public const string Activity = Base + "/visits/{visitId}/activity";  // POST VisitActivityRequest
        public const string CheckOut = Base + "/visits/{visitId}/check-out"; // POST VisitCheckOutRequest
        public const string Mine = Base + "/visits/mine";             // GET ?fromUtc&toUtc
        public const string Assigned = Base + "/visits/assigned";     // GET planned visits for me
        public const string Details = Base + "/visits/{visitId}";     // GET
        public const string Plan = Base + "/visits/plan";             // POST VisitPlanRequest (supervisor)
        public const string Approve = Base + "/visits/{visitId}/approve"; // POST ReviewDecisionRequest (supervisor)
        public const string Masters = Base + "/visits/masters";       // GET visit types & purposes
    }

    public static class Fuel
    {
        public const string Create = Base + "/fuel";                  // POST FuelSubmitRequest (idempotent by FuelTransactionId)
        public const string AttachReceipt = Base + "/fuel/{id}/receipt"; // POST FuelReceiptAttachRequest (deferred receipt; idempotent on evidence ids)
        public const string Mine = Base + "/fuel/mine";               // GET
        public const string Verify = Base + "/fuel/{id}/verify";      // POST ReviewDecisionRequest (admin)
        public const string Alerts = Base + "/fuel/alerts";           // GET (admin)
        public const string Ocr = Base + "/fuel/ocr";                 // POST multipart (file + kind) -> ServerOcrResponse (capture-time server OCR pre-fill)
        public const string Vehicles = Base + "/fuel/vehicles";       // GET vehicles assigned/allowed for me
        public const string VehiclePlates = Base + "/fuel/vehicle-plates"; // GET normalised active fleet plates (plate strings only; for on-device OCR correction)
        public const string LastOdometer = Base + "/fuel/vehicles/{vehicleId}/last-odometer"; // GET
        public const string CaptureWorkflow = Base + "/fuel/capture-workflow"; // GET ?knownVersion= -> FuelCaptureWorkflowDto (effective steps for me)
    }

    public static class Evidence
    {
        public const string Upload = Base + "/evidence/{evidenceId}"; // PUT multipart: metadata (EvidenceUploadMetadata as form fields) + file
        public const string Status = Base + "/evidence/status";       // POST EvidenceStatusRequest -> which ids exist
    }

    /// <summary>Office archive agent (Option B photo offload). Authenticated by the ArchiveAgent API key, not a user token.</summary>
    public static class Archive
    {
        public const string Pending = Base + "/archive/pending";               // GET ?afterRowNo&take -> files not yet archived
        public const string File = Base + "/archive/file/{evidenceId}";        // GET the file bytes to archive
        public const string Confirm = Base + "/archive/confirm";               // POST ArchiveConfirmRequest -> per-item accept/reject
        public const string RestoreRequests = Base + "/archive/restore-requests"; // GET files an admin asked to restore
        public const string Restore = Base + "/archive/restore/{evidenceId}";  // PUT multipart file -> push an offloaded file back
    }

    public static class Sync
    {
        public const string Status = Base + "/sync/status";           // POST SyncStatusRequest -> server statuses for client ids
        public const string Heartbeat = Base + "/sync/heartbeat";     // POST DeviceHeartbeatRequest
    }

    public static class Common
    {
        public const string Activity = Base + "/activity";            // GET ?employeeId&dateLocal (admin, scoped) or own
        public const string Notifications = Base + "/notifications";  // GET my notifications
        public const string NotificationRead = Base + "/notifications/{id}/read"; // POST
        public const string Reports = Base + "/reports/{reportCode}"; // GET (admin) ?format=json|csv|xlsx|pdf
        public const string Health = "health";
    }

    // ------------------------------ Enterprise modules (ENTERPRISE_MODULES_DESIGN §8) ------------------------------

    public static class Access
    {
        public const string Me = Base + "/access/me";                           // GET MyAccessResponse
        public const string User = Base + "/access/users/{employeeId}";         // GET UserAccessDto / PUT UpdateUserAccessRequest (access.manage)
        public const string Roles = Base + "/access/roles";                     // GET AccessRolesResponse (access.manage)
        public const string RolePermissions = Base + "/access/roles/{roleId}/permissions"; // PUT UpdateRolePermissionsRequest (role.manage)
        public const string Audit = Base + "/access/audit";                     // GET ?employeeId=&from=&to= (access.manage)
    }

    public static class Leave
    {
        public const string Masters = Base + "/leave/masters";                  // GET LeaveMastersResponse
        public const string Create = Base + "/leave";                           // POST LeaveSubmitRequest (idempotent by LeaveRequestId)
        public const string Mine = Base + "/leave/mine";                        // GET ?from=&to=
        public const string Details = Base + "/leave/{id}";                     // GET LeaveRequestDto
        public const string Withdraw = Base + "/leave/{id}/withdraw";           // POST LeaveWithdrawRequest
        public const string Respond = Base + "/leave/{id}/respond";             // POST LeaveRespondRequest (clarification reply)
        public const string Attachments = Base + "/leave/{id}/attachments";     // POST multipart (LeaveAttachmentUploadMetadata as form fields) + file
        public const string Approvals = Base + "/leave/approvals";              // GET pending for caller
        public const string Decision = Base + "/leave/{id}/decision";           // POST LeaveDecisionRequest (idempotent by DecisionIntentId)
        public const string Balance = Base + "/leave/balance";                  // GET LeaveBalanceResponse
        public const string Team = Base + "/leave/team";                        // GET ?from=&to= (leave.view.team)
    }

    public static class SalarySlips
    {
        public const string Verify = Base + "/salary-slips/verify";             // POST SalarySlipVerifyRequest
        public const string List = Base + "/salary-slips";                      // GET (header X-SalarySlip-Grant)
        public const string Pdf = Base + "/salary-slips/{id}/pdf";              // GET ?disposition=inline|attachment
        /// <summary>Header carrying the verification grant returned by Verify.</summary>
        public const string GrantHeader = "X-SalarySlip-Grant";
    }

    public static class Broadcasts
    {
        public const string Meta = Base + "/broadcasts/meta";                   // GET BroadcastMetaResponse
        public const string Create = Base + "/broadcasts";                      // POST BroadcastCreateRequest (idempotent by BroadcastId)
        public const string Inbox = Base + "/broadcasts/inbox";                 // GET ?since= (marks DeliveredToApp)
        public const string Read = Base + "/broadcasts/{id}/read";              // POST BroadcastReadRequest
        public const string Ack = Base + "/broadcasts/{id}/ack";                // POST BroadcastAckRequest
        public const string Attachment = Base + "/broadcasts/{id}/attachment";  // GET
        public const string Sent = Base + "/broadcasts/sent";                   // GET (broadcast.reports)
        public const string Report = Base + "/broadcasts/{id}/report";          // GET BroadcastReportResponse (broadcast.reports)
    }

    public static class Devices
    {
        public const string PushToken = Base + "/devices/push-token";           // POST PushTokenRequest
    }

    public static class Security
    {
        public const string DeviceEvents = Base + "/security/device-events";    // POST DeviceEventsRequest -> EventIngestResponse
        public const string AuditEvents = Base + "/security/audit-events";      // POST AuditEventsRequest -> EventIngestResponse
        public const string Status = Base + "/security/status";                 // GET SecurityStatusResponse
        public const string Alerts = Base + "/security/alerts";                 // GET (security.alerts)
        public const string ResolveAlert = Base + "/security/alerts/{id}/resolve"; // POST ResolveAlertRequest (security.alerts)
    }

    /// <summary>Header carrying the client-generated idempotency key for non-entity POSTs (e.g. gps-batch).</summary>
    public const string IdempotencyHeader = "Idempotency-Key";
    /// <summary>Header carrying the device's own UTC clock at send time (for clock-skew analysis).</summary>
    public const string DeviceClockHeader = "X-Device-Clock-Utc";
    public const string AppVersionHeader = "X-App-Version";
    public const string DeviceIdHeader = "X-Device-Id";
    public const string LanguageHeader = "Accept-Language";
}
