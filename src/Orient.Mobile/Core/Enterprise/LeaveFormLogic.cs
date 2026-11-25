using Orient.Application.Leave;
using Orient.Contracts;
using Orient.Domain;

namespace Orient.Mobile.Core.Enterprise;

/// <summary>What the employee sees for a leave request / decision that may not have reached the server yet.</summary>
public enum LocalActionState
{
    /// <summary>Saved on the phone, no upload attempt yet.</summary>
    SavedOnDevice,
    /// <summary>Upload attempted or waiting for the network.</summary>
    PendingUpload,
    /// <summary>The server refused it (kept with the reason in Pending Uploads).</summary>
    UploadError,
    /// <summary>The server accepted it: show the server's own status.</summary>
    ServerConfirmed
}

/// <summary>
/// Glue between the leave masters (GET leave/masters, cached) and the shared pure rules in Orient.Application.Leave
/// (LeaveCalendar / LeaveCalculator / LeaveRules are linked into the app). The server stays authoritative.
/// </summary>
public static class LeaveFormLogic
{
    public static LeaveRuleSettings RulesFor(LeaveSettingsDto s, LeavePolicyDto? policy) => new()
    {
        ShortLeaveMaximumHours = s.ShortLeaveMaximumHours,
        ShortLeaveMaxPerMonth = s.ShortLeaveMaxPerMonth,
        AllowBackdatedShortLeave = s.AllowBackdatedShortLeave,
        ShortLeaveMinAdvanceMinutes = s.ShortLeaveMinAdvanceMinutes,
        ShiftStart = LeaveCalculator.TryParseTime(s.ShiftStartTime, out var st) ? st : new TimeOnly(9, 30),
        ShiftEnd = LeaveCalculator.TryParseTime(s.ShiftEndTime, out var et) ? et : new TimeOnly(18, 30),
        AllowBackdatedLeave = s.AllowBackdatedLeave,
        LeaveMaxBackdatedDays = s.LeaveMaxBackdatedDays,
        AllowChangeFromDate = s.AllowChangeFromDate,
        Mode = LeaveCalculator.ParseMode(s.LeaveHolidayCalculationMode),
        MaxDaysPerRequest = policy?.MaxDaysPerRequest,
        MinAdvanceDays = policy?.MinAdvanceDays ?? 0,
        PolicyAllowBackdated = policy?.AllowBackdated,
        PolicyBackdatedMaxDays = policy?.BackdatedMaxDays,
        RequiresAttachmentAfterDays = policy?.RequiresAttachmentAfterDays
    };

    public static LeaveCalendar CalendarFor(LeaveMastersResponse m) =>
        LeaveCalendar.FromSettings(m.Settings.WeeklyOffDays, m.Holidays.Select(h => DateOnly.FromDateTime(h.DateLocal)));

    /// <summary>
    /// Leave category to pre-select: short leave ⇒ the SHL type when the server offers one; full day ⇒ the purpose's
    /// DefaultLeaveTypeId when offered, else the first non-short type. Null when nothing fits.
    /// </summary>
    public static int? DefaultLeaveType(LeavePurposeDto? purpose, LeaveKind kind, IReadOnlyList<LeaveTypeDto> types)
    {
        if (types.Count == 0) return null;
        bool IsShort(LeaveTypeDto t) => string.Equals(t.Code, LeaveTypeCodes.Short, StringComparison.OrdinalIgnoreCase);
        if (kind == LeaveKind.Short)
            return types.FirstOrDefault(IsShort)?.LeaveTypeId ?? (purpose?.DefaultLeaveTypeId is int d && types.Any(t => t.LeaveTypeId == d) ? d : types[0].LeaveTypeId);
        if (purpose?.DefaultLeaveTypeId is int def && types.Any(t => t.LeaveTypeId == def && !IsShort(t))) return def;
        return types.FirstOrDefault(t => !IsShort(t))?.LeaveTypeId;
    }

    /// <summary>Leave types offered for the chosen kind (the SHL type only for short leave, never for full day).</summary>
    public static IReadOnlyList<LeaveTypeDto> TypesFor(LeaveKind kind, IReadOnlyList<LeaveTypeDto> types)
    {
        bool IsShort(LeaveTypeDto t) => string.Equals(t.Code, LeaveTypeCodes.Short, StringComparison.OrdinalIgnoreCase);
        var list = kind == LeaveKind.FullDay ? types.Where(t => !IsShort(t)).ToList() : types.ToList();
        return list.Count > 0 ? list : types;
    }

    public static ExistingLeave ToExisting(Guid id, LeaveKind kind, LeaveStatus status, DateTime fromLocal, DateTime toLocal, string? fromTime, string? toTime) =>
        new(id, kind, status, DateOnly.FromDateTime(fromLocal), DateOnly.FromDateTime(toLocal),
            LeaveCalculator.TryParseTime(fromTime, out var f) ? f : null,
            LeaveCalculator.TryParseTime(toTime, out var t) ? t : null);

    /// <summary>
    /// State to show for a locally created item. <paramref name="serverConfirmed"/> = the outbox row reached the server.
    /// </summary>
    public static LocalActionState StateOf(bool serverConfirmed, int attempts, bool uploadError) =>
        serverConfirmed ? LocalActionState.ServerConfirmed
        : uploadError ? LocalActionState.UploadError
        : attempts > 0 ? LocalActionState.PendingUpload
        : LocalActionState.SavedOnDevice;

    /// <summary>Remarks are mandatory for Reject and Clarify (design §4).</summary>
    public static bool RemarksRequired(LeaveDecision d) => d is LeaveDecision.Reject or LeaveDecision.Clarify or LeaveDecision.HrOverrideReject;

    /// <summary>Allowed attachment content types for a medical attachment.</summary>
    public static bool AttachmentTypeAllowed(string? contentType) => contentType is "application/pdf" or "image/jpeg";

    public const long MaxAttachmentBytes = 5 * 1024 * 1024;
}
