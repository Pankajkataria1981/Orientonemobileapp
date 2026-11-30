namespace Orient.Domain;

/// <summary>AppPermission.ActionName values (VARCHAR(20)).</summary>
public static class PermissionActions
{
    public const string View = "View";
    public const string Create = "Create";
    public const string Edit = "Edit";
    public const string Submit = "Submit";
    public const string Approve = "Approve";
    public const string Reject = "Reject";
    public const string Download = "Download";
    public const string Export = "Export";
    public const string Delete = "Delete";
    public const string Configure = "Configure";
    public const string Administer = "Administer";
}

/// <summary>AppPermission.Module values (portal matrix grouping).</summary>
public static class PermissionModules
{
    public const string App = "App";
    public const string Attendance = "Attendance";
    public const string Duty = "Duty";
    public const string Tracking = "Tracking";
    public const string Visit = "Visit";
    public const string Fuel = "Fuel";
    public const string Leave = "Leave";
    public const string SalarySlip = "SalarySlip";
    public const string Broadcast = "Broadcast";
    public const string Alerts = "Alerts";
    public const string Users = "Users";
    public const string Administration = "Administration";
    public const string Reports = "Reports";
    public const string Security = "Security";
}

/// <summary>Metadata of one permission code (seeded into AppPermission by migration 0025).</summary>
/// <param name="Code">Lower-case dotted code used in JWTs and policies (perm:{code}).</param>
/// <param name="DisplayName">Spec name, e.g. "Leave.ApproveTeam" (AppPermission.DisplayName VARCHAR(64)).</param>
public sealed record PermissionInfo(
    string Code,
    string DisplayName,
    string Module,
    string ActionName,
    bool IsSensitive,
    bool IsMobileFeature,
    int SortOrder);

/// <summary>
/// Single registry of every permission code with its metadata (design §1 table). Used to seed AppPermission,
/// render the portal matrix and build the mobile menu. Codes not in the design table (pre-existing ones) carry
/// descriptive display names.
/// </summary>
public static class PermissionRegistry
{
    private static PermissionInfo P(string code, string display, string module, string action, int sort,
        bool sensitive = false, bool mobile = false) => new(code, display, module, action, sensitive, mobile, sort);

    public static readonly IReadOnlyList<PermissionInfo> All = new[]
    {
        // App access
        P(Permissions.MobileUse, "App.MobileUse", PermissionModules.App, PermissionActions.View, 100, mobile: true),

        // Attendance
        P(Permissions.AttendanceMark, "Attendance.Mark", PermissionModules.Attendance, PermissionActions.Submit, 200, mobile: true),
        P(Permissions.AttendanceHistory, "Attendance.History", PermissionModules.Attendance, PermissionActions.View, 210, mobile: true),
        P(Permissions.AttendanceView, "Attendance.View", PermissionModules.Attendance, PermissionActions.View, 220),
        P(Permissions.AttendanceVerify, "Attendance.Approve", PermissionModules.Attendance, PermissionActions.Approve, 230),
        P(Permissions.AttendanceCorrect, "Attendance.Admin", PermissionModules.Attendance, PermissionActions.Administer, 240),

        // Duty
        P(Permissions.DutyStart, "Duty.Start", PermissionModules.Duty, PermissionActions.Submit, 300, mobile: true),
        P(Permissions.DutyEnd, "Duty.End", PermissionModules.Duty, PermissionActions.Submit, 310, mobile: true),
        P(Permissions.DutyHistory, "Duty.ViewHistory", PermissionModules.Duty, PermissionActions.View, 320, mobile: true),

        // Tracking ("Tracking.ViewTeam" is realised by two codes: live + history)
        P(Permissions.TrackingOwn, "Tracking.OwnRoute", PermissionModules.Tracking, PermissionActions.View, 400, mobile: true),
        P(Permissions.TrackingViewLive, "Tracking.ViewTeam", PermissionModules.Tracking, PermissionActions.View, 410, sensitive: true, mobile: true),
        P(Permissions.TrackingViewHistory, "Tracking.ViewTeamHistory", PermissionModules.Tracking, PermissionActions.View, 420, sensitive: true, mobile: true),
        P(Permissions.TrackingViewAll, "Tracking.ViewAll", PermissionModules.Tracking, PermissionActions.View, 430, sensitive: true),
        P(Permissions.TrackingSettings, "Tracking.Settings", PermissionModules.Tracking, PermissionActions.Configure, 440),

        // Visits
        P(Permissions.VisitOwn, "Visit.View", PermissionModules.Visit, PermissionActions.View, 500, mobile: true),
        P(Permissions.VisitCreate, "Visit.Create", PermissionModules.Visit, PermissionActions.Create, 510, mobile: true),
        P(Permissions.VisitCheckIn, "Visit.CheckIn", PermissionModules.Visit, PermissionActions.Submit, 520, mobile: true),
        P(Permissions.VisitCheckOut, "Visit.CheckOut", PermissionModules.Visit, PermissionActions.Submit, 530, mobile: true),
        P(Permissions.VisitPlan, "Visit.Plan", PermissionModules.Visit, PermissionActions.Create, 540),
        P(Permissions.VisitApprove, "Visit.Approve", PermissionModules.Visit, PermissionActions.Approve, 550),
        P(Permissions.VisitView, "Visit.ViewTeam", PermissionModules.Visit, PermissionActions.View, 560),
        P(Permissions.VisitAdmin, "Visit.Admin", PermissionModules.Visit, PermissionActions.Administer, 570),

        // Fuel
        P(Permissions.FuelOwn, "Fuel.View", PermissionModules.Fuel, PermissionActions.View, 600, mobile: true),
        P(Permissions.FuelCreate, "Fuel.Create", PermissionModules.Fuel, PermissionActions.Create, 610, mobile: true),
        P(Permissions.FuelView, "Fuel.ViewTeam", PermissionModules.Fuel, PermissionActions.View, 620),
        P(Permissions.FuelVerify, "Fuel.Verify", PermissionModules.Fuel, PermissionActions.Approve, 630),
        P(Permissions.FuelApprove, "Fuel.Approve", PermissionModules.Fuel, PermissionActions.Approve, 640),
        P(Permissions.FuelAdmin, "Fuel.Admin", PermissionModules.Fuel, PermissionActions.Administer, 650),
        P(Permissions.VehicleManage, "Vehicles.Manage", PermissionModules.Fuel, PermissionActions.Administer, 660),
        P(Permissions.FuelWorkflowManage, "Fuel.Workflow.Manage", PermissionModules.Fuel, PermissionActions.Administer, 665),

        // Leave
        P(Permissions.LeaveApply, "Leave.Apply", PermissionModules.Leave, PermissionActions.Submit, 700, mobile: true),
        P(Permissions.LeaveOwn, "Leave.ViewOwn", PermissionModules.Leave, PermissionActions.View, 710, mobile: true),
        P(Permissions.LeaveWithdraw, "Leave.Withdraw", PermissionModules.Leave, PermissionActions.Edit, 720, mobile: true),
        P(Permissions.LeaveApproveTeam, "Leave.ApproveTeam", PermissionModules.Leave, PermissionActions.Approve, 730, mobile: true),
        P(Permissions.LeaveViewTeam, "Leave.ViewTeam", PermissionModules.Leave, PermissionActions.View, 740, mobile: true),
        P(Permissions.LeaveAdmin, "Leave.Admin", PermissionModules.Leave, PermissionActions.Administer, 750, sensitive: true),

        // Salary slips
        P(Permissions.SalarySlipOwn, "SalarySlip.ViewOwn", PermissionModules.SalarySlip, PermissionActions.View, 800, sensitive: true, mobile: true),
        P(Permissions.SalarySlipDownload, "SalarySlip.DownloadOwn", PermissionModules.SalarySlip, PermissionActions.Download, 810, sensitive: true, mobile: true),
        P(Permissions.SalarySlipUpload, "SalarySlip.Upload", PermissionModules.SalarySlip, PermissionActions.Create, 820, sensitive: true),
        P(Permissions.SalarySlipImport, "SalarySlip.Import", PermissionModules.SalarySlip, PermissionActions.Create, 830, sensitive: true),
        P(Permissions.SalarySlipAdmin, "SalarySlip.Admin", PermissionModules.SalarySlip, PermissionActions.Administer, 840, sensitive: true),

        // Broadcast
        P(Permissions.BroadcastView, "Broadcast.View", PermissionModules.Broadcast, PermissionActions.View, 900, mobile: true),
        P(Permissions.BroadcastCreateTeam, "Broadcast.CreateTeam", PermissionModules.Broadcast, PermissionActions.Create, 910, mobile: true),
        P(Permissions.BroadcastCreateDept, "Broadcast.CreateDepartment", PermissionModules.Broadcast, PermissionActions.Create, 920, mobile: true),
        P(Permissions.BroadcastCreateAll, "Broadcast.CreateAll", PermissionModules.Broadcast, PermissionActions.Create, 930, mobile: true),
        P(Permissions.BroadcastSchedule, "Broadcast.Schedule", PermissionModules.Broadcast, PermissionActions.Create, 940, mobile: true),
        P(Permissions.BroadcastReports, "Broadcast.ViewReports", PermissionModules.Broadcast, PermissionActions.View, 950, mobile: true),
        P(Permissions.BroadcastAdmin, "Broadcast.Admin", PermissionModules.Broadcast, PermissionActions.Administer, 960),

        // Alerts
        P(Permissions.AlertView, "Alerts.View", PermissionModules.Alerts, PermissionActions.View, 1000),
        P(Permissions.AlertManage, "Alerts.Manage", PermissionModules.Alerts, PermissionActions.Edit, 1010),

        // Users / access
        P(Permissions.EmployeeView, "Users.View", PermissionModules.Users, PermissionActions.View, 1100),
        P(Permissions.EmployeeCreate, "Users.Create", PermissionModules.Users, PermissionActions.Create, 1110),
        P(Permissions.EmployeeManage, "Users.Edit", PermissionModules.Users, PermissionActions.Edit, 1120),
        P(Permissions.AccessManage, "Users.AssignPermissions", PermissionModules.Users, PermissionActions.Administer, 1130, sensitive: true),
        P(Permissions.RoleManage, "Roles.Manage", PermissionModules.Users, PermissionActions.Administer, 1140, sensitive: true),
        P(Permissions.DeviceManage, "Devices.Manage", PermissionModules.Users, PermissionActions.Administer, 1150),

        // Administration
        P(Permissions.SettingsManage, "Settings.Manage", PermissionModules.Administration, PermissionActions.Configure, 1200, sensitive: true),
        P(Permissions.CompanyManage, "Company.Manage", PermissionModules.Administration, PermissionActions.Configure, 1210),
        P(Permissions.AppReleaseManage, "AppRelease.Manage", PermissionModules.Administration, PermissionActions.Administer, 1220),
        P(Permissions.EvidenceView, "Evidence.View", PermissionModules.Administration, PermissionActions.View, 1230),

        // Reports
        P(Permissions.ReportView, "Reports.View", PermissionModules.Reports, PermissionActions.View, 1300),
        P(Permissions.ReportExport, "Reports.Export", PermissionModules.Reports, PermissionActions.Export, 1310),

        // Security / audit
        P(Permissions.AuditView, "Audit.View", PermissionModules.Security, PermissionActions.View, 1400, sensitive: true),
        P(Permissions.SecurityAlerts, "Security.ViewAlerts", PermissionModules.Security, PermissionActions.View, 1410, sensitive: true),
    };

    private static readonly Dictionary<string, PermissionInfo> ByCode =
        All.ToDictionary(p => p.Code, StringComparer.Ordinal);

    public static PermissionInfo? Find(string? code) =>
        code is not null && ByCode.TryGetValue(code, out var p) ? p : null;

    public static bool IsKnown(string? code) => code is not null && ByCode.ContainsKey(code);

    public static IEnumerable<PermissionInfo> MobileFeatures => All.Where(p => p.IsMobileFeature);

    public static IEnumerable<IGrouping<string, PermissionInfo>> ByModule() =>
        All.OrderBy(p => p.SortOrder).GroupBy(p => p.Module);
}

/// <summary>Binding mobile menu keys (design §1.5).</summary>
public static class MenuKeys
{
    public const string Attendance = "attendance";
    public const string MyAttendance = "my_attendance";
    public const string Duty = "duty";
    public const string MyRoute = "my_route";
    public const string NewVisit = "new_visit";
    public const string Visits = "visits";
    public const string Fuel = "fuel";
    public const string FuelHistory = "fuel_history";
    public const string LeaveApply = "leave_apply";
    public const string LeaveMine = "leave_mine";
    public const string LeaveApprovals = "leave_approvals";
    public const string SalarySlips = "salary_slips";
    public const string Inbox = "inbox";
    public const string BroadcastCreate = "broadcast_create";
    public const string BroadcastReports = "broadcast_reports";
    public const string TeamTracking = "team_tracking";
    public const string PendingUploads = "pending_uploads";
    public const string Settings = "settings";
}

/// <summary>
/// One mobile menu entry. Visible when the user holds ANY of <see cref="RequiredAnyOf"/>; an empty list means always shown.
/// <see cref="Route"/> is the suggested mobile Shell route; <see cref="Icon"/> a glyph/icon key for the app.
/// </summary>
public sealed record MenuDefinition(
    string Key,
    int Order,
    IReadOnlyList<string> RequiredAnyOf,
    string TitleEn,
    string TitleHi,
    string Icon,
    string Route)
{
    public bool AlwaysVisible => RequiredAnyOf.Count == 0;

    public bool IsVisibleFor(IReadOnlySet<string> permissions) =>
        AlwaysVisible || RequiredAnyOf.Any(permissions.Contains);
}

/// <summary>MenuKey → required permission(s) (any-of) and order. Server builds MyAccessResponse.Menu from this.</summary>
public static class MenuMap
{
    private static MenuDefinition M(string key, int order, string en, string hi, string icon, string route, params string[] anyOf) =>
        new(key, order, anyOf, en, hi, icon, route);

    public static readonly IReadOnlyList<MenuDefinition> All = new[]
    {
        M(MenuKeys.Attendance, 10, "Attendance", "उपस्थिति", "attendance", "attendance", Permissions.AttendanceMark),
        M(MenuKeys.MyAttendance, 20, "My Attendance", "मेरी उपस्थिति", "history", "myattendance", Permissions.AttendanceHistory, Permissions.AttendanceMark),
        M(MenuKeys.Duty, 30, "Duty", "ड्यूटी", "duty", "duty", Permissions.DutyStart, Permissions.DutyEnd),
        M(MenuKeys.MyRoute, 40, "My Route", "मेरा मार्ग", "route", "myroute", Permissions.TrackingOwn),
        M(MenuKeys.NewVisit, 50, "New Visit", "नई विज़िट", "visit_new", "newvisit", Permissions.VisitCreate),
        M(MenuKeys.Visits, 60, "Visits", "विज़िट", "visits", "visits", Permissions.VisitOwn, Permissions.VisitCreate),
        M(MenuKeys.Fuel, 70, "Fuel Entry", "ईंधन प्रविष्टि", "fuel", "fuel", Permissions.FuelCreate),
        M(MenuKeys.FuelHistory, 80, "Fuel History", "ईंधन इतिहास", "fuel_history", "fuelhistory", Permissions.FuelOwn, Permissions.FuelCreate),
        M(MenuKeys.LeaveApply, 90, "Apply Leave", "अवकाश आवेदन", "leave_apply", "leaveapply", Permissions.LeaveApply),
        M(MenuKeys.LeaveMine, 100, "My Leave", "मेरे अवकाश", "leave", "myleave", Permissions.LeaveOwn, Permissions.LeaveApply),
        M(MenuKeys.LeaveApprovals, 110, "Leave Approvals", "अवकाश स्वीकृति", "approvals", "leaveapprovals", Permissions.LeaveApproveTeam),
        M(MenuKeys.SalarySlips, 120, "Salary Slips", "वेतन पर्ची", "salary", "salaryslips", Permissions.SalarySlipOwn),
        M(MenuKeys.Inbox, 130, "Inbox", "संदेश", "inbox", "inbox", Permissions.BroadcastView),
        M(MenuKeys.BroadcastCreate, 140, "New Broadcast", "नया प्रसारण", "broadcast", "broadcastcreate",
            Permissions.BroadcastCreateTeam, Permissions.BroadcastCreateDept, Permissions.BroadcastCreateAll),
        M(MenuKeys.BroadcastReports, 150, "Broadcast Reports", "प्रसारण रिपोर्ट", "report", "broadcastreports", Permissions.BroadcastReports),
        M(MenuKeys.TeamTracking, 160, "Team Tracking", "टीम ट्रैकिंग", "team", "teamtracking", Permissions.TrackingViewLive, Permissions.TrackingViewAll),
        M(MenuKeys.PendingUploads, 900, "Pending Uploads", "लंबित अपलोड", "upload", "pending"),
        M(MenuKeys.Settings, 910, "Settings", "सेटिंग्स", "settings", "settings"),
    };

    /// <summary>Keys still usable after the offline permission snapshot expired (ValidUntilUtc passed).</summary>
    public static readonly IReadOnlyList<string> OfflineExpiredKeys = new[] { MenuKeys.PendingUploads, MenuKeys.Settings, MenuKeys.Inbox };

    private static readonly Dictionary<string, MenuDefinition> ByKey = All.ToDictionary(m => m.Key, StringComparer.Ordinal);

    public static MenuDefinition? Find(string? key) => key is not null && ByKey.TryGetValue(key, out var m) ? m : null;

    /// <summary>Visible menu entries for the given effective permissions, ordered.</summary>
    public static IReadOnlyList<MenuDefinition> VisibleFor(IReadOnlySet<string> permissions) =>
        All.Where(m => m.IsVisibleFor(permissions)).OrderBy(m => m.Order).ToList();
}
