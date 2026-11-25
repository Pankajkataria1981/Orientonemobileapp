namespace Orient.Domain;

// Enterprise modules (ENTERPRISE_MODULES_DESIGN). Numeric values are persisted (TINYINT) — never renumber.

// ------------------------------------------------ Leave (§4) ------------------------------------------------

public enum LeaveKind : byte
{
    Short = 1,
    FullDay = 2
}

/// <summary>AppLeaveRequest.Status. Value 1 is intentionally unused (reserved).</summary>
public enum LeaveStatus : byte
{
    PendingApproval = 2,
    Approved = 3,
    Rejected = 4,
    Cancelled = 5,             // withdrawn by the employee
    ClarificationRequired = 6
}

public enum LeaveDecision : byte
{
    Approve = 1,
    Reject = 2,
    Clarify = 3,
    HrOverrideApprove = 4,
    HrOverrideReject = 5
}

public enum MarriageFor : byte
{
    Self = 1,
    Brother = 2,
    Sister = 3
}

/// <summary>LeaveHolidayCalculationMode setting values.</summary>
public enum LeaveHolidayCalculationMode : byte
{
    WorkingDays = 1,
    CalendarDays = 2
}

/// <summary>AppLeaveTypeMaster.Code values (seeded entitlement categories).</summary>
public static class LeaveTypeCodes
{
    public const string Casual = "CL";
    public const string Sick = "SL";
    public const string Earned = "EL";
    public const string Compensatory = "CO";
    public const string WithoutPay = "LWP";
    public const string Short = "SHL";
}

/// <summary>AppLeaveBalanceLedger.EntryType values.</summary>
public static class LeaveLedgerEntryTypes
{
    public const string Opening = "Opening";
    public const string Debit = "Debit";
    public const string Reversal = "Reversal";
    public const string Adjustment = "Adjustment";
}

public static class LeaveStatuses
{
    /// <summary>Statuses that block an overlapping new request (design §4).</summary>
    public static readonly IReadOnlyList<LeaveStatus> Active =
        new[] { LeaveStatus.PendingApproval, LeaveStatus.Approved, LeaveStatus.ClarificationRequired };

    public static bool IsActive(LeaveStatus s) =>
        s is LeaveStatus.PendingApproval or LeaveStatus.Approved or LeaveStatus.ClarificationRequired;
}

// --------------------------------------------- Salary slips (§5) --------------------------------------------

public enum SalarySlipFileStatus : byte
{
    Available = 1,
    Withdrawn = 2,
    Damaged = 3
}

/// <summary>AppSalarySlipImportItem.Outcome values.</summary>
public static class SalarySlipImportOutcomes
{
    public const string Imported = "Imported";
    public const string Replaced = "Replaced";
    public const string DuplicateFile = "DuplicateFile";
    public const string DuplicateMonth = "DuplicateMonth";
    public const string InvalidPdf = "InvalidPdf";
    public const string Damaged = "Damaged";
    public const string UnmappedCard = "UnmappedCard";
    public const string BadName = "BadName";
}

/// <summary>AppSalarySlipVerificationAudit.FailureReason values (internal only; never shown to the employee).</summary>
public static class SalarySlipVerificationFailures
{
    public const string CardMismatch = "CardMismatch";
    public const string DobMismatch = "DobMismatch";
    public const string DojMismatch = "DojMismatch";
    public const string NoHrData = "NoHrData";
    public const string Locked = "Locked";
}

/// <summary>AppSalarySlipAccessAudit.Action values.</summary>
public static class SalarySlipAccessActions
{
    public const string List = "List";
    public const string View = "View";
    public const string Download = "Download";
    public const string Denied = "Denied";
}

// ----------------------------------------------- Broadcast (§6) ---------------------------------------------

public enum BroadcastPriority : byte
{
    Normal = 1,
    Important = 2,
    Emergency = 3
}

public enum BroadcastStatus : byte
{
    Scheduled = 1,
    Sending = 2,
    Sent = 3,
    Cancelled = 4,
    Expired = 5
}

/// <summary>"Delivered" means DeliveredToApp only; provider acceptance is neither delivery nor read.</summary>
public enum BroadcastDeliveryStatus : byte
{
    Pending = 1,
    AcceptedByProvider = 2,
    Failed = 3,
    DeliveredToApp = 4
}

/// <summary>Broadcast target kinds (BroadcastTargetDto.Kind / TargetJson).</summary>
public static class BroadcastTargetKinds
{
    public const string All = "All";
    public const string Units = "Units";
    public const string Departments = "Departments";
    public const string Roles = "Roles";
    public const string Employees = "Employees";
    public const string Groups = "Groups";
    public static readonly IReadOnlyList<string> Every = new[] { All, Units, Departments, Roles, Employees, Groups };
}

/// <summary>AppBroadcastDelivery.Channel values.</summary>
public static class BroadcastChannels
{
    public const string Push = "push";
    public const string Inbox = "inbox";
}

/// <summary>Android notification channel ids (design §6).</summary>
public static class NotificationChannels
{
    public const string Normal = "orient_normal";
    public const string Important = "orient_important";
    public const string Emergency = "orient_emergency";

    public static string For(BroadcastPriority p) => p switch
    {
        BroadcastPriority.Emergency => Emergency,
        BroadcastPriority.Important => Important,
        _ => Normal
    };
}

// ------------------------------------- Device security / GPS integrity (§3) ---------------------------------

/// <summary>AppGPSIntegrityEvent.RiskLevel (TINYINT 1..5).</summary>
public enum LocationIntegrityRisk : byte
{
    Normal = 1,
    Uncertain = 2,
    Suspicious = 3,
    HighRisk = 4,
    RequiresManualReview = 5
}

/// <summary>AppGPSIntegrityEvent.Cause (stored as the member name, VARCHAR(20)).</summary>
public enum GpsIntegrityCause : byte
{
    Unknown = 0,
    UserPermission = 1,
    DeviceSetting = 2,
    SignalLoss = 3,
    BackgroundRestriction = 4
}

/// <summary>AppGPSIntegrityEvent.Source values.</summary>
public static class GpsIntegritySources
{
    public const string Device = "D";
    public const string Server = "S";
}

/// <summary>AppGPSIntegrityEvent.EventType values; also used as reason codes by LocationIntegrityAnalyzer.</summary>
public static class GpsIntegrityEventTypes
{
    public const string PermissionDenied = "PermissionDenied";
    public const string PermissionRevoked = "PermissionRevoked";
    public const string LocationServiceOff = "LocationServiceOff";
    public const string FixUnavailable = "FixUnavailable";
    public const string AccuracyLow = "AccuracyLow";
    public const string UpdateDelayed = "UpdateDelayed";
    public const string BackgroundRestricted = "BackgroundRestricted";
    public const string LocationRestored = "LocationRestored";
    public const string MockLocationFlag = "MockLocationFlag";
    public const string ImpossibleSpeed = "ImpossibleSpeed";
    public const string SuspiciousJump = "SuspiciousJump";
    public const string RepeatedIdenticalFix = "RepeatedIdenticalFix";
    public const string TimestampInconsistent = "TimestampInconsistent";
    public const string EvidenceDisagreement = "EvidenceDisagreement";

    public static readonly IReadOnlyList<string> All = new[]
    {
        PermissionDenied, PermissionRevoked, LocationServiceOff, FixUnavailable, AccuracyLow, UpdateDelayed,
        BackgroundRestricted, LocationRestored, MockLocationFlag, ImpossibleSpeed, SuspiciousJump,
        RepeatedIdenticalFix, TimestampInconsistent, EvidenceDisagreement
    };
}

/// <summary>AppConnectivityEvent.EventType values. Never display a cause such as "data switched off".</summary>
public static class ConnectivityEventTypes
{
    public const string MobileDataLost = "MobileDataLost";
    public const string MobileDataRestored = "MobileDataRestored";
    public const string WifiDisconnected = "WifiDisconnected";
    public const string WifiConnected = "WifiConnected";
    public const string InternetUnavailable = "InternetUnavailable";
    public const string InternetRestored = "InternetRestored";
    public const string ApiConnectionFailed = "ApiConnectionFailed";
    public const string ServerUnreachable = "ServerUnreachable";
    public const string SyncDelayed = "SyncDelayed";

    public static readonly IReadOnlyList<string> All = new[]
    {
        MobileDataLost, MobileDataRestored, WifiDisconnected, WifiConnected, InternetUnavailable, InternetRestored,
        ApiConnectionFailed, ServerUnreachable, SyncDelayed
    };

    /// <summary>The only permitted display text for a connectivity loss event.</summary>
    public const string LossDisplayText = "Connectivity interrupted — reason not confirmed";

    public static bool IsLoss(string? eventType) => eventType is MobileDataLost or WifiDisconnected or InternetUnavailable
        or ApiConnectionFailed or ServerUnreachable or SyncDelayed;
}

/// <summary>AppDeviceSecurityEvent.EventType values (indicators only, never proof).</summary>
public static class DeviceSecurityEventTypes
{
    public const string RootIndicator = "RootIndicator";
    public const string DebuggerAttached = "DebuggerAttached";
    public const string AppTampered = "AppTampered";
    public const string IntegrityCheckFailed = "IntegrityCheckFailed";
    public const string IntegrityCheckPassed = "IntegrityCheckPassed";
    public const string DeveloperOptionsOn = "DeveloperOptionsOn";
    public const string ClockChanged = "ClockChanged";
    public const string PermissionChanged = "PermissionChanged";

    public static readonly IReadOnlyList<string> All = new[]
    {
        RootIndicator, DebuggerAttached, AppTampered, IntegrityCheckFailed, IntegrityCheckPassed, DeveloperOptionsOn,
        ClockChanged, PermissionChanged
    };
}

/// <summary>Alert Details prefixes stating the nature of a security alert (design §3).</summary>
public static class SecurityAlertNature
{
    public const string ServerObservedGap = "Server-observed communication gap";
    public const string DeviceReportedPermissionChange = "Device-reported permission change";
    public const string DeviceReportedLocationFailure = "Device-reported location failure";
    public const string SuspectedManipulation = "Suspected manipulation";
}

// ------------------------------------------------- Audit (§2) -----------------------------------------------

/// <summary>AppAuditEvent.EventCategory values (VARCHAR(20)).</summary>
public static class AuditEventCategory
{
    public const string Business = "Business";
    public const string Security = "Security";
    public const string Admin = "Admin";
    public const string Device = "Device";
    public const string Access = "Access";
    public static readonly IReadOnlyList<string> All = new[] { Business, Security, Admin, Device, Access };
    public static bool IsValid(string? v) => v is Business or Security or Admin or Device or Access;
}

/// <summary>AppAuditEvent.EventSeverity (TINYINT 1..4).</summary>
public enum AuditEventSeverity : byte
{
    Info = 1,
    Warning = 2,
    High = 3,
    Critical = 4
}

/// <summary>AppAuditEvent.EventResult values (VARCHAR(10)).</summary>
public static class AuditEventResult
{
    public const string Success = "Success";
    public const string Failure = "Failure";
    public const string Denied = "Denied";
    public static readonly IReadOnlyList<string> All = new[] { Success, Failure, Denied };
    public static bool IsValid(string? v) => v is Success or Failure or Denied;
}

/// <summary>Per-item outcome of idempotent event uploads (device-events / audit-events).</summary>
public static class IngestOutcomes
{
    public const string Accepted = "accepted";
    public const string Duplicate = "duplicate";
    public const string Rejected = "rejected";
}
