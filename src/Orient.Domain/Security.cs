namespace Orient.Domain;

/// <summary>System role names (seeded into AppRole). Custom roles may be added by administrators.</summary>
public static class Roles
{
    public const string SuperAdmin = "SuperAdmin";
    public const string Admin = "Admin";
    public const string HRManager = "HRManager";
    public const string FleetManager = "FleetManager";
    public const string Supervisor = "Supervisor";
    public const string Auditor = "Auditor";
    public const string Employee = "Employee";

    public static readonly string[] All = { SuperAdmin, Admin, HRManager, FleetManager, Supervisor, Auditor, Employee };
}

/// <summary>
/// Fine-grained permission codes (seeded into AppPermission, mapped in AppRolePermission).
/// ASP.NET Core policies are registered with the same names: policy "perm:{code}".
/// </summary>
public static class Permissions
{
    // Mobile self-service
    public const string MobileUse = "mobile.use";

    // Tracking
    public const string TrackingViewLive = "tracking.view.live";
    public const string TrackingViewHistory = "tracking.view.history";

    // Attendance
    public const string AttendanceView = "attendance.view";
    public const string AttendanceVerify = "attendance.verify";
    public const string AttendanceCorrect = "attendance.correct";

    // Visits
    public const string VisitView = "visit.view";
    public const string VisitPlan = "visit.plan";
    public const string VisitApprove = "visit.approve";

    // Fuel / Vehicles
    public const string FuelView = "fuel.view";
    public const string FuelVerify = "fuel.verify";
    public const string VehicleManage = "vehicle.manage";
    /// <summary>Configure the fuel-capture workflow (which steps, order, mandatory/optional) at Global/Role/User scope.</summary>
    public const string FuelWorkflowManage = "fuel.workflow.manage";

    // Alerts
    public const string AlertView = "alert.view";
    public const string AlertManage = "alert.manage";

    // Administration
    public const string EmployeeView = "employee.view";
    public const string EmployeeManage = "employee.manage";
    public const string DeviceManage = "device.manage";
    public const string RoleManage = "role.manage";
    public const string SettingsManage = "settings.manage";
    public const string AuditView = "audit.view";
    public const string ReportView = "report.view";
    public const string ReportExport = "report.export";
    public const string AppReleaseManage = "app.release.manage";
    public const string CompanyManage = "company.manage";
    public const string EvidenceView = "evidence.view";

    // ---- Enterprise modules (ENTERPRISE_MODULES_DESIGN §1). Spec names in PermissionRegistry. ----

    // Attendance / duty / tracking (self-service)
    public const string AttendanceMark = "attendance.mark";
    public const string AttendanceHistory = "attendance.history";
    public const string DutyStart = "duty.start";
    public const string DutyEnd = "duty.end";
    public const string DutyHistory = "duty.history";
    public const string TrackingOwn = "tracking.own";
    /// <summary>Tracking endpoints/pages ignore the data scope (tracking only).</summary>
    public const string TrackingViewAll = "tracking.view.all";
    public const string TrackingSettings = "tracking.settings";

    // Visits
    public const string VisitOwn = "visit.own";
    public const string VisitCreate = "visit.create";
    public const string VisitCheckIn = "visit.checkin";
    public const string VisitCheckOut = "visit.checkout";
    public const string VisitAdmin = "visit.admin";

    // Fuel
    public const string FuelOwn = "fuel.own";
    public const string FuelCreate = "fuel.create";
    public const string FuelApprove = "fuel.approve";
    public const string FuelAdmin = "fuel.admin";

    // Leave
    public const string LeaveApply = "leave.apply";
    public const string LeaveOwn = "leave.own";
    public const string LeaveWithdraw = "leave.withdraw";
    public const string LeaveApproveTeam = "leave.approve.team";
    public const string LeaveViewTeam = "leave.view.team";
    public const string LeaveAdmin = "leave.admin";

    // Salary slips
    public const string SalarySlipOwn = "salaryslip.own";
    public const string SalarySlipDownload = "salaryslip.download";
    public const string SalarySlipUpload = "salaryslip.upload";
    public const string SalarySlipImport = "salaryslip.import";
    public const string SalarySlipAdmin = "salaryslip.admin";

    // Broadcast
    public const string BroadcastView = "broadcast.view";
    public const string BroadcastCreateTeam = "broadcast.create.team";
    public const string BroadcastCreateDept = "broadcast.create.dept";
    public const string BroadcastCreateAll = "broadcast.create.all";
    public const string BroadcastSchedule = "broadcast.schedule";
    public const string BroadcastReports = "broadcast.reports";
    public const string BroadcastAdmin = "broadcast.admin";

    // Users / access / security
    public const string EmployeeCreate = "employee.create";
    public const string AccessManage = "access.manage";
    public const string SecurityAlerts = "security.alerts";

    public static readonly string[] All =
    {
        MobileUse, TrackingViewLive, TrackingViewHistory, AttendanceView, AttendanceVerify, AttendanceCorrect,
        VisitView, VisitPlan, VisitApprove, FuelView, FuelVerify, VehicleManage, FuelWorkflowManage, AlertView, AlertManage,
        EmployeeView, EmployeeManage, DeviceManage, RoleManage, SettingsManage, AuditView, ReportView, ReportExport,
        AppReleaseManage, CompanyManage, EvidenceView,
        // enterprise modules
        AttendanceMark, AttendanceHistory, DutyStart, DutyEnd, DutyHistory, TrackingOwn, TrackingViewAll, TrackingSettings,
        VisitOwn, VisitCreate, VisitCheckIn, VisitCheckOut, VisitAdmin, FuelOwn, FuelCreate, FuelApprove, FuelAdmin,
        LeaveApply, LeaveOwn, LeaveWithdraw, LeaveApproveTeam, LeaveViewTeam, LeaveAdmin,
        SalarySlipOwn, SalarySlipDownload, SalarySlipUpload, SalarySlipImport, SalarySlipAdmin,
        BroadcastView, BroadcastCreateTeam, BroadcastCreateDept, BroadcastCreateAll, BroadcastSchedule, BroadcastReports, BroadcastAdmin,
        EmployeeCreate, AccessManage, SecurityAlerts
    };

    /// <summary>Self-service set granted to every role holding mobile.use (design §1.1).</summary>
    public static readonly string[] SelfService =
    {
        AttendanceMark, AttendanceHistory, DutyStart, DutyEnd, DutyHistory, TrackingOwn, VisitOwn, VisitCreate,
        VisitCheckIn, VisitCheckOut, FuelOwn, FuelCreate, LeaveApply, LeaveOwn, LeaveWithdraw, SalarySlipOwn,
        SalarySlipDownload, BroadcastView
    };

    public const string PolicyPrefix = "perm:";
    public static string Policy(string permission) => PolicyPrefix + permission;
}

/// <summary>JWT claim types used across API, Admin and Mobile.</summary>
public static class OrientClaims
{
    public const string EmployeeId = "emp_id";
    public const string EmployeeCode = "emp_code";
    public const string DeviceId = "dev_id";
    public const string Permission = "perm";
    public const string SessionId = "sid";
    public const string DepartmentId = "dept_id";
    /// <summary>Data scope: "all" (organisation), "dept" (own department), "team" (direct reports), "self".</summary>
    public const string DataScope = "scope_data";
    /// <summary>AppUserCredential.AccessVersion at token issue time (hint only; the server re-resolves permissions).</summary>
    public const string AccessVersion = "acc_ver";
}

/// <summary>AppUserPermissionOverride.Effect values (CHAR(1)).</summary>
public static class PermissionEffects
{
    public const string Grant = "G";
    public const string Deny = "D";
    public static bool IsValid(string? effect) => effect is Grant or Deny;
}

/// <summary>AppUserScopeAssignment.ScopeType values (CHAR(1)).</summary>
public static class ScopeAssignmentTypes
{
    public const string Department = "D";
    public const string Unit = "U";
    public static bool IsValid(string? type) => type is Department or Unit;
}
