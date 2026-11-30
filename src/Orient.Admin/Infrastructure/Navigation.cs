using Orient.Domain;

namespace Orient.Admin.Infrastructure;

/// <summary>Menu entry; shown when the user holds ANY of <paramref name="AnyOf"/> (current DB permissions).</summary>
public sealed record NavItem(string Title, string Controller, string Action, string Icon, params string[] AnyOf);
public sealed record NavGroup(string Title, IReadOnlyList<NavItem> Items);

/// <summary>Portal menu. Items are shown only when the user holds the permission (the controllers enforce it again).</summary>
public static class Navigation
{
    public static readonly IReadOnlyList<NavGroup> Groups = new[]
    {
        new NavGroup("Overview", new[]
        {
            new NavItem("Dashboard", "Dashboard", "Index", "bi-speedometer2", Permissions.ReportView),
        }),
        new NavGroup("Tracking", new[]
        {
            new NavItem("Live Employee Tracking", "EmployeeLiveTracking", "Index", "bi-broadcast-pin", Permissions.TrackingViewLive),
            new NavItem("Employee Route History", "EmployeeRouteHistory", "Index", "bi-signpost-split", Permissions.TrackingViewHistory),
            new NavItem("Employee Daily Activity", "EmployeeDailyActivity", "Index", "bi-calendar3-week", Permissions.TrackingViewHistory),
        }),
        new NavGroup("Operations", new[]
        {
            new NavItem("Attendance Management", "Attendance", "Index", "bi-person-check", Permissions.AttendanceView),
            new NavItem("Visit Dashboard", "Visit", "Dashboard", "bi-geo-alt", Permissions.VisitView),
            new NavItem("Visit History", "Visit", "History", "bi-clock-history", Permissions.VisitView),
            new NavItem("Visit Planning", "VisitPlanning", "Index", "bi-calendar-plus", Permissions.VisitPlan),
            new NavItem("Fuel Management", "Fuel", "Index", "bi-fuel-pump", Permissions.FuelView),
            new NavItem("Vehicle Management", "Vehicle", "Index", "bi-truck", Permissions.VehicleManage),
            new NavItem("Fuel Workflow", "FuelWorkflow", "Index", "bi-list-check", Permissions.FuelWorkflowManage),
        }),
        new NavGroup("Leave & HR", new[]
        {
            new NavItem("Leave Requests", "Leave", "Index", "bi-calendar2-check", Security.PortalPolicies.Leave),
            new NavItem("Leave Masters", "LeaveMasters", "Index", "bi-journal-text", Permissions.LeaveAdmin),
            new NavItem("Leave Balances", "LeaveMasters", "Balances", "bi-123", Permissions.LeaveAdmin),
            new NavItem("Salary Slips", "SalarySlip", "Index", "bi-file-earmark-lock", Security.PortalPolicies.SalarySlip),
            new NavItem("Salary Slip Mapping", "SalarySlip", "Mapping", "bi-person-vcard", Permissions.SalarySlipAdmin),
        }),
        new NavGroup("Broadcasts", new[]
        {
            new NavItem("Broadcasts", "Broadcast", "Index", "bi-megaphone", Security.PortalPolicies.Broadcast),
            new NavItem("New broadcast", "Broadcast", "Create", "bi-send", Permissions.BroadcastCreateTeam, Permissions.BroadcastCreateDept, Permissions.BroadcastCreateAll),
            new NavItem("Recipient groups", "Broadcast", "Groups", "bi-people-fill", Permissions.BroadcastCreateTeam, Permissions.BroadcastCreateDept, Permissions.BroadcastCreateAll),
        }),
        new NavGroup("Monitoring", new[]
        {
            new NavItem("Fraud & Exception Alerts", "Alerts", "Index", "bi-exclamation-triangle", Permissions.AlertView),
            new NavItem("Pending Synchronisation", "SyncHealth", "Index", "bi-arrow-repeat", Permissions.DeviceManage),
            new NavItem("Reports & Analytics", "Reports", "Index", "bi-bar-chart-line", Permissions.ReportView),
            new NavItem("Security Dashboard", "SecurityDashboard", "Index", "bi-shield-exclamation", Permissions.SecurityAlerts),
        }),
        new NavGroup("Administration", new[]
        {
            new NavItem("Employee Management", "Employee", "Index", "bi-people", Permissions.EmployeeView),
            new NavItem("Employee Access", "Access", "Index", "bi-person-lock", Permissions.AccessManage),
            new NavItem("Departments", "Department", "Index", "bi-diagram-3", Permissions.EmployeeManage),
            new NavItem("Units", "Unit", "Index", "bi-grid-3x3-gap", Permissions.EmployeeManage),
            new NavItem("Reporting Locations", "ReportingLocation", "Index", "bi-pin-map", Permissions.EmployeeManage),
            new NavItem("Devices", "Device", "Index", "bi-phone", Permissions.DeviceManage),
            new NavItem("Password reset requests", "PasswordReset", "Index", "bi-key", Permissions.EmployeeManage),
            new NavItem("Visit Masters", "VisitMasters", "Index", "bi-list-check", Permissions.VisitPlan),
            new NavItem("User Roles & Permissions", "Roles", "Index", "bi-shield-lock", Permissions.RoleManage),
            new NavItem("Settings", "Settings", "Index", "bi-sliders", Permissions.SettingsManage),
            new NavItem("Photo Archive", "Archive", "Index", "bi-hdd-stack", Permissions.SettingsManage),
            new NavItem("Company Profile", "Company", "Index", "bi-building", Permissions.CompanyManage),
            new NavItem("App Releases", "AppRelease", "Index", "bi-android2", Permissions.AppReleaseManage),
            new NavItem("Security Audit", "SecurityAudit", "Index", "bi-shield-check", Permissions.AuditView),
        }),
    };
}

/// <summary>Display helpers for enum-coded columns.</summary>
public static class Labels
{
    public static string Verification(byte? s) => s switch
    {
        0 => "Received", 1 => "Under verification", 2 => "Verified", 3 => "Flagged for review", 4 => "Rejected", _ => "—"
    };

    public static string VerificationCss(byte? s) => s switch
    {
        2 => "text-bg-success", 3 => "text-bg-warning", 4 => "text-bg-danger", 1 => "text-bg-info", _ => "text-bg-secondary"
    };

    public static string Risk(byte? r) => r switch
    {
        0 => "None", 1 => "Low", 2 => "Medium", 3 => "High", 4 => "Manual review", _ => "—"
    };

    public static string RiskCss(byte? r) => r switch
    {
        1 => "text-bg-info", 2 => "text-bg-warning", 3 => "text-bg-danger", 4 => "text-bg-danger", _ => "text-bg-light border"
    };

    public static string Severity(byte s) => s switch { 1 => "Info", 2 => "Warning", 3 => "High", 4 => "Critical", _ => s.ToString() };
    public static string SeverityCss(byte s) => s switch { 1 => "text-bg-info", 2 => "text-bg-warning", 3 => "text-bg-danger", 4 => "text-bg-dark", _ => "text-bg-secondary" };
    public static string AlertStatus(byte s) => s switch { 1 => "Open", 2 => "Acknowledged", 3 => "Resolved", 4 => "Dismissed", _ => s.ToString() };
    public static string AlertType(short t) => Enum.IsDefined(typeof(Orient.Domain.AlertType), t) ? Split(((Orient.Domain.AlertType)t).ToString()) : t.ToString();
    public static string VisitStatus(byte s) => s switch { 1 => "Pending", 2 => "In progress", 3 => "Completed", 4 => "Rescheduled", 5 => "Cancelled", 6 => "Missed", _ => s.ToString() };
    public static string VisitStatusCss(byte s) => s switch { 1 => "text-bg-secondary", 2 => "text-bg-info", 3 => "text-bg-success", 4 => "text-bg-warning", 5 => "text-bg-dark", 6 => "text-bg-danger", _ => "text-bg-light" };
    public static string Priority(byte p) => p switch { 1 => "Low", 2 => "Normal", 3 => "High", 4 => "Urgent", _ => p.ToString() };
    public static string Outcome(byte? o) => o switch { 1 => "Successful", 2 => "Partially completed", 3 => "Not completed", 4 => "Party not available", 5 => "Rescheduled", 9 => "Other", _ => "—" };
    public static string FuelType(byte f) => f switch { 1 => "Petrol", 2 => "Diesel", 3 => "CNG", _ => f.ToString() };
    public static string FuelUnit(byte f) => f == 3 ? "kg" : "L";
    public static string AttendanceType(byte t) => t == 1 ? "Check-in" : t == 2 ? "Check-out" : t.ToString();
    public static string Category(byte c) => c switch { 1 => "Office", 2 => "Reporting place", 3 => "Field duty", 4 => "Work from anywhere", 5 => "Site", _ => c.ToString() };
    public static string DeviceStatus(byte s) => s switch { 0 => "Pending approval", 1 => "Approved", 2 => "Revoked", 3 => "Blocked", _ => s.ToString() };
    public static string DeviceStatusCss(byte s) => s switch { 0 => "text-bg-warning", 1 => "text-bg-success", 2 => "text-bg-danger", 3 => "text-bg-dark", _ => "text-bg-secondary" };
    public static string OcrSource(byte? s) => s switch { 1 => "Device", 2 => "Server", 3 => "Manual", _ => "—" };
    public static string EvidenceKind(byte k) => Enum.IsDefined(typeof(Orient.Domain.EvidenceKind), k) ? Split(((Orient.Domain.EvidenceKind)k).ToString()) : k.ToString();
    public static string ActivityType(short t) => Enum.IsDefined(typeof(Orient.Domain.ActivityType), t) ? Split(((Orient.Domain.ActivityType)t).ToString()) : t.ToString();
    public static string ActivityIcon(short t) => t switch
    {
        1 => "bi-box-arrow-in-right", 2 => "bi-box-arrow-right", 3 => "bi-person-check", 4 => "bi-play-circle", 5 => "bi-stop-circle",
        6 => "bi-signpost", 7 => "bi-geo-alt-fill", 8 => "bi-geo-alt", 9 => "bi-fuel-pump", 10 => "bi-receipt", 11 => "bi-arrow-repeat",
        12 => "bi-exclamation-diamond", _ => "bi-dot"
    };
    public static string LoginResult(byte r) => Enum.IsDefined(typeof(LoginResultCode), r) ? Split(((LoginResultCode)r).ToString()) : r.ToString();
    public static string LiveStatus(LiveTrackingStatus s) => s switch
    {
        LiveTrackingStatus.TrackingActive => "Tracking Active",
        LiveTrackingStatus.LocationFresh => "Location Fresh",
        LiveTrackingStatus.LocationStale => "Location Stale",
        LiveTrackingStatus.Offline => "Offline",
        LiveTrackingStatus.GpsUnavailable => "GPS Unavailable",
        LiveTrackingStatus.DutyEnded => "Duty Ended",
        _ => s.ToString()
    };
    public static string TrackingEvent(byte? t) => t is null ? "—" : Enum.IsDefined(typeof(TrackingEventType), t.Value) ? Split(((TrackingEventType)t.Value).ToString()) : t.ToString()!;

    // ---------------------------------------------------------------- enterprise modules
    public static string LeaveStatus(byte s) => s switch { 2 => "Pending approval", 3 => "Approved", 4 => "Rejected", 5 => "Withdrawn", 6 => "Clarification required", _ => s.ToString() };
    public static string LeaveStatusCss(byte s) => s switch { 2 => "text-bg-warning", 3 => "text-bg-success", 4 => "text-bg-danger", 5 => "text-bg-secondary", 6 => "text-bg-info", _ => "text-bg-light" };
    public static string LeaveKind(byte k) => k == 1 ? "Short leave" : "Full day";
    public static string LeaveDecision(Orient.Domain.LeaveDecision? d) => d switch
    {
        Orient.Domain.LeaveDecision.Approve => "Approved", Orient.Domain.LeaveDecision.Reject => "Rejected", Orient.Domain.LeaveDecision.Clarify => "Clarification requested",
        Orient.Domain.LeaveDecision.HrOverrideApprove => "HR override: approved", Orient.Domain.LeaveDecision.HrOverrideReject => "HR override: rejected", _ => "—"
    };
    public static string BroadcastStatus(Orient.Domain.BroadcastStatus s) => s switch
    {
        Orient.Domain.BroadcastStatus.Scheduled => "Scheduled", Orient.Domain.BroadcastStatus.Sending => "Sending", Orient.Domain.BroadcastStatus.Sent => "Sent",
        Orient.Domain.BroadcastStatus.Cancelled => "Cancelled", Orient.Domain.BroadcastStatus.Expired => "Expired", _ => s.ToString()
    };
    public static string BroadcastStatusCss(Orient.Domain.BroadcastStatus s) => s switch
    {
        Orient.Domain.BroadcastStatus.Scheduled => "text-bg-info", Orient.Domain.BroadcastStatus.Sent => "text-bg-success", Orient.Domain.BroadcastStatus.Cancelled => "text-bg-secondary",
        Orient.Domain.BroadcastStatus.Expired => "text-bg-dark", _ => "text-bg-warning"
    };
    public static string Priority(Orient.Domain.BroadcastPriority p) => p switch
    {
        Orient.Domain.BroadcastPriority.Emergency => "Emergency", Orient.Domain.BroadcastPriority.Important => "Important", _ => "Normal"
    };
    public static string PriorityCss(Orient.Domain.BroadcastPriority p) => p switch
    {
        Orient.Domain.BroadcastPriority.Emergency => "text-bg-danger", Orient.Domain.BroadcastPriority.Important => "text-bg-warning", _ => "text-bg-light border"
    };
    public static string Delivery(Orient.Domain.BroadcastDeliveryStatus s) => s switch
    {
        Orient.Domain.BroadcastDeliveryStatus.DeliveredToApp => "Delivered (fetched by app)", Orient.Domain.BroadcastDeliveryStatus.AcceptedByProvider => "Accepted by push provider",
        Orient.Domain.BroadcastDeliveryStatus.Failed => "Failed", _ => "Pending"
    };
    public static string GpsRisk(byte r) => r switch { 1 => "Normal", 2 => "Uncertain", 3 => "Suspicious", 4 => "High risk", 5 => "Requires manual review", _ => r.ToString() };
    public static string GpsRiskCss(byte r) => r switch { 3 => "text-bg-warning", 4 or 5 => "text-bg-danger", 2 => "text-bg-info", _ => "text-bg-light border" };
    public static string SlipStatus(byte s) => s switch { 1 => "Available", 2 => "Withdrawn", 3 => "Damaged", _ => s.ToString() };
    public static string ImportOutcomeCss(string o) => o switch
    {
        "Imported" => "text-bg-success", "Replaced" => "text-bg-info", "DuplicateFile" or "DuplicateMonth" => "text-bg-secondary", "UnmappedCard" => "text-bg-warning", _ => "text-bg-danger"
    };

    public static string Split(string pascal) =>
        System.Text.RegularExpressions.Regex.Replace(pascal, "(?<=[a-z0-9])([A-Z])", " $1");
}
