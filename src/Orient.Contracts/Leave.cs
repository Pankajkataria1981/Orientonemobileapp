using Orient.Domain;

namespace Orient.Contracts;

// ------------------------------------ Leave (ENTERPRISE_MODULES_DESIGN Â§4) ------------------------------------
// Local dates are DateTime with the date part only (*Local), local times are "HH:mm" strings â€” same convention as
// the visit DTOs. LeaveRequestId / DecisionIntentId / WithdrawIntentId are generated on the device (idempotency keys).
// Identity fields (employee, manager, department) are never taken from the client.

public sealed record LeaveTypeDto
{
    public int LeaveTypeId { get; init; }
    public string Code { get; init; } = "";
    public string Name { get; init; } = "";
    public string? NameHindi { get; init; }
    public bool TracksBalance { get; init; }
}

public sealed record LeavePurposeDto
{
    public int PurposeId { get; init; }
    public string Name { get; init; } = "";
    public string? NameHindi { get; init; }
    public int? DefaultLeaveTypeId { get; init; }
    public bool RequiresEligibility { get; init; }
    public bool AllowsAttachment { get; init; }
    /// <summary>Medical: attachment visible only to leave.admin and the employee.</summary>
    public bool AttachmentRestricted { get; init; }
    public bool ShowMarriageFor { get; init; }
    public int SortOrder { get; init; }
}

public sealed record HolidayDto
{
    [System.Text.Json.Serialization.JsonConverter(typeof(LocalDateJsonConverter))]
    public DateTime DateLocal { get; init; }
    public string Name { get; init; } = "";
    public string? NameHindi { get; init; }
}

public sealed record LeavePolicyDto
{
    public int LeaveTypeId { get; init; }
    public int? MaxDaysPerRequest { get; init; }
    public int MinAdvanceDays { get; init; }
    public bool AllowBackdated { get; init; }
    public int BackdatedMaxDays { get; init; }
    public int? RequiresAttachmentAfterDays { get; init; }
    public bool AllowNegativeBalance { get; init; }
}

/// <summary>Leave-related settings (mirrors the AppSettings keys) so the app validates exactly like the server.</summary>
public sealed record LeaveSettingsDto
{
    public double ShortLeaveMaximumHours { get; init; } = 2;
    public int ShortLeaveMaxPerMonth { get; init; } = 2;
    public bool AllowBackdatedShortLeave { get; init; }
    public int ShortLeaveMinAdvanceMinutes { get; init; }
    public string ShiftStartTime { get; init; } = "09:30";
    public string ShiftEndTime { get; init; } = "18:30";
    public bool AllowBackdatedLeave { get; init; }
    public int LeaveMaxBackdatedDays { get; init; } = 3;
    public bool AllowChangeFromDate { get; init; } = true;
    public bool LeaveBalanceValidationEnabled { get; init; }
    /// <summary>"WorkingDays" | "CalendarDays".</summary>
    public string LeaveHolidayCalculationMode { get; init; } = "WorkingDays";
    /// <summary>Comma-separated weekday abbreviations, e.g. "Sun" or "Sat,Sun".</summary>
    public string WeeklyOffDays { get; init; } = "Sun";
    public bool AllowWithdrawApproved { get; init; } = true;
    public int LeaveApprovalLevels { get; init; } = 1;
}

/// <summary>Read-only identity block shown on the apply page (from the server, never editable).</summary>
public sealed record LeaveIdentityDto
{
    public int EmployeeId { get; init; }
    public string EmployeeCode { get; init; } = "";
    public string FullName { get; init; } = "";
    public string? FullNameHindi { get; init; }
    public string? Department { get; init; }
    public string? Designation { get; init; }
    public string? ReportingManagerName { get; init; }
    public string? ReportingManagerCode { get; init; }
}

/// <summary>GET leave/masters.</summary>
public sealed record LeaveMastersResponse
{
    public LeaveIdentityDto Identity { get; init; } = new();
    public IReadOnlyList<LeaveTypeDto> Types { get; init; } = Array.Empty<LeaveTypeDto>();
    /// <summary>Already filtered by eligibility (e.g. Maternity only when eligible).</summary>
    public IReadOnlyList<LeavePurposeDto> Purposes { get; init; } = Array.Empty<LeavePurposeDto>();
    /// <summary>Holidays applicable to the caller for the next 400 days.</summary>
    public IReadOnlyList<HolidayDto> Holidays { get; init; } = Array.Empty<HolidayDto>();
    public IReadOnlyList<LeavePolicyDto> Policies { get; init; } = Array.Empty<LeavePolicyDto>();
    public LeaveSettingsDto Settings { get; init; } = new();
    public DateTime TodayLocal { get; init; }
    public DateTime ServerTimeUtc { get; init; }
}

/// <summary>POST leave (idempotent by LeaveRequestId).</summary>
public sealed record LeaveSubmitRequest
{
    public Guid LeaveRequestId { get; init; }
    public LeaveKind LeaveKind { get; init; } = LeaveKind.FullDay;
    public int LeaveTypeId { get; init; }
    public int PurposeId { get; init; }
    public MarriageFor? MarriageFor { get; init; }
    [System.Text.Json.Serialization.JsonConverter(typeof(LocalDateJsonConverter))]
    public DateTime FromDateLocal { get; init; }
    /// <summary>Full day: number of days (working or calendar per LeaveHolidayCalculationMode). Ignored for short leave.</summary>
    public int? DayCount { get; init; }
    /// <summary>Informational: the To date the app computed. The server recomputes and its value wins.</summary>
    [System.Text.Json.Serialization.JsonConverter(typeof(NullableLocalDateJsonConverter))]
    public DateTime? ToDateLocal { get; init; }
    /// <summary>Short leave only: "HH:mm".</summary>
    public string? FromTimeLocal { get; init; }
    public string? ToTimeLocal { get; init; }
    public string Remarks { get; init; } = "";
    public DateTime DeviceCreatedUtc { get; init; }
}

/// <summary>A validation problem (codes: Orient.Application.Leave.LeaveErrorCodes).</summary>
public sealed record LeaveValidationErrorDto
{
    public string Code { get; init; } = "";
    public string Message { get; init; } = "";
}

public sealed record LeaveSubmitResult
{
    public Guid LeaveRequestId { get; init; }
    public bool AlreadyExisted { get; init; }
    public LeaveStatus Status { get; init; }
    [System.Text.Json.Serialization.JsonConverter(typeof(LocalDateJsonConverter))]
    public DateTime FromDateLocal { get; init; }
    [System.Text.Json.Serialization.JsonConverter(typeof(LocalDateJsonConverter))]
    public DateTime ToDateLocal { get; init; }
    public decimal? DayCount { get; init; }
    public decimal? WorkingDayCount { get; init; }
    public int? DurationMinutes { get; init; }
    public bool AttachmentRequired { get; init; }
    public DateTime ServerReceivedUtc { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

public sealed record LeaveApprovalStepDto
{
    public int Level { get; init; }
    public int? ApproverEmployeeId { get; init; }
    public string? ApproverName { get; init; }
    public LeaveDecision? Decision { get; init; }
    public string? Remarks { get; init; }
    public DateTime? DecidedUtc { get; init; }
}

public sealed record LeaveAttachmentDto
{
    public Guid AttachmentId { get; init; }
    public string FileName { get; init; } = "";
    public string ContentType { get; init; } = "";
    public long SizeBytes { get; init; }
    public bool Restricted { get; init; }
    public DateTime UploadedUtc { get; init; }
}

public sealed record LeaveRequestDto
{
    public Guid LeaveRequestId { get; init; }
    public int EmployeeId { get; init; }
    public string EmployeeCode { get; init; } = "";
    public string EmployeeName { get; init; } = "";
    public string? Department { get; init; }
    public LeaveKind LeaveKind { get; init; }
    public int LeaveTypeId { get; init; }
    public string LeaveTypeName { get; init; } = "";
    public int PurposeId { get; init; }
    public string PurposeName { get; init; } = "";
    public MarriageFor? MarriageFor { get; init; }
    [System.Text.Json.Serialization.JsonConverter(typeof(LocalDateJsonConverter))]
    public DateTime FromDateLocal { get; init; }
    [System.Text.Json.Serialization.JsonConverter(typeof(LocalDateJsonConverter))]
    public DateTime ToDateLocal { get; init; }
    public string? FromTimeLocal { get; init; }
    public string? ToTimeLocal { get; init; }
    public int? DurationMinutes { get; init; }
    public decimal? DayCount { get; init; }
    public decimal? WorkingDayCount { get; init; }
    public string Remarks { get; init; } = "";
    public LeaveStatus Status { get; init; }
    public int CurrentLevel { get; init; }
    public int RequiredLevels { get; init; }
    [System.Text.Json.Serialization.JsonConverter(typeof(LocalDateJsonConverter))]
    public DateTime ApplicationDateLocal { get; init; }
    public DateTime ServerReceivedUtc { get; init; }
    public DateTime? DecidedUtc { get; init; }
    public IReadOnlyList<LeaveApprovalStepDto> Approvals { get; init; } = Array.Empty<LeaveApprovalStepDto>();
    public IReadOnlyList<LeaveAttachmentDto> Attachments { get; init; } = Array.Empty<LeaveAttachmentDto>();
    /// <summary>Server-evaluated: the caller may withdraw / reply to a clarification / decide now.</summary>
    public bool CanWithdraw { get; init; }
    public bool CanRespond { get; init; }
    public bool CanDecide { get; init; }
}

/// <summary>POST leave/{id}/withdraw.</summary>
public sealed record LeaveWithdrawRequest
{
    public Guid WithdrawIntentId { get; init; }
    public string? Reason { get; init; }
    public DateTime? DeviceActionUtc { get; init; }
}

/// <summary>POST leave/{id}/respond (clarification reply).</summary>
public sealed record LeaveRespondRequest
{
    public Guid ResponseIntentId { get; init; }
    public string Remarks { get; init; } = "";
    public DateTime? DeviceActionUtc { get; init; }
}

/// <summary>POST leave/{id}/decision (idempotent by DecisionIntentId). Reject/Clarify require remarks.</summary>
public sealed record LeaveDecisionRequest
{
    public Guid DecisionIntentId { get; init; }
    public LeaveDecision Decision { get; init; }
    public string Remarks { get; init; } = "";
    public DateTime? DeviceDecisionUtc { get; init; }
}

/// <summary>Result of withdraw / respond / decision.</summary>
public sealed record LeaveActionResult
{
    public Guid LeaveRequestId { get; init; }
    /// <summary>True when this intent id had already been processed (idempotent replay).</summary>
    public bool AlreadyProcessed { get; init; }
    public LeaveStatus Status { get; init; }
    public int CurrentLevel { get; init; }
    public DateTime ServerUtc { get; init; }
}

/// <summary>Multipart form fields for POST leave/{id}/attachments.</summary>
public sealed record LeaveAttachmentUploadMetadata
{
    public Guid AttachmentId { get; init; }
    public string FileName { get; init; } = "";
    public string ContentType { get; init; } = "";
    /// <summary>Lower-case hex SHA-256 of the uploaded bytes.</summary>
    public string Sha256 { get; init; } = "";
    public long SizeBytes { get; init; }
}

public sealed record LeaveBalanceDto
{
    public int LeaveTypeId { get; init; }
    public string Code { get; init; } = "";
    public string Name { get; init; } = "";
    public int PeriodYear { get; init; }
    public decimal? Opening { get; init; }
    public decimal? Used { get; init; }
    public decimal? Pending { get; init; }
    /// <summary>Null = balance not maintained for this type/employee (never a fictitious value).</summary>
    public decimal? Available { get; init; }
    /// <summary>"HR" | "ERP" | null.</summary>
    public string? Source { get; init; }
}

public sealed record LeaveBalanceResponse
{
    public IReadOnlyList<LeaveBalanceDto> Items { get; init; } = Array.Empty<LeaveBalanceDto>();
    public bool ValidationEnabled { get; init; }
}
