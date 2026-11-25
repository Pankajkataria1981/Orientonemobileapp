using System.Globalization;
using Orient.Domain;

namespace Orient.Application.Leave;

/// <summary>Stable machine-readable leave validation codes (returned to API clients and used by the app).</summary>
public static class LeaveErrorCodes
{
    public const string DayCountInvalid = "LEAVE_DAY_COUNT_INVALID";
    public const string TooManyDays = "LEAVE_TOO_MANY_DAYS";
    public const string ToDateUnresolvable = "LEAVE_TO_DATE_UNRESOLVABLE";
    public const string FromDateNotWorkingDay = "LEAVE_FROM_NOT_WORKING_DAY";
    public const string FromDateLocked = "LEAVE_FROM_DATE_LOCKED";
    public const string BackdatedNotAllowed = "LEAVE_BACKDATED_NOT_ALLOWED";
    public const string BackdatedTooFar = "LEAVE_BACKDATED_TOO_FAR";
    public const string AdvanceNoticeRequired = "LEAVE_ADVANCE_NOTICE_REQUIRED";
    public const string Overlap = "LEAVE_OVERLAP";
    public const string ShortTimeMissing = "SHORT_LEAVE_TIME_MISSING";
    public const string ShortEndBeforeStart = "SHORT_LEAVE_END_NOT_AFTER_START";
    public const string ShortOutsideShift = "SHORT_LEAVE_OUTSIDE_SHIFT";
    public const string ShortTooLong = "SHORT_LEAVE_TOO_LONG";
    public const string ShortMonthlyLimit = "SHORT_LEAVE_MONTHLY_LIMIT";
    public const string ShortNonWorkingDay = "SHORT_LEAVE_NON_WORKING_DAY";
    public const string ShortBackdatedNotAllowed = "SHORT_LEAVE_BACKDATED_NOT_ALLOWED";
    public const string ShortAdvanceNoticeRequired = "SHORT_LEAVE_ADVANCE_NOTICE_REQUIRED";
    public const string ShortMultiDay = "SHORT_LEAVE_SINGLE_DAY_ONLY";
}

/// <summary>One validation problem: stable code + English message.</summary>
public sealed record LeaveValidationError(string Code, string Message);

/// <summary>An existing request of the same employee, used for overlap and monthly-limit checks.</summary>
public sealed record ExistingLeave(
    Guid LeaveRequestId,
    LeaveKind Kind,
    LeaveStatus Status,
    DateOnly From,
    DateOnly To,
    TimeOnly? FromTime = null,
    TimeOnly? ToTime = null);

/// <summary>Effective rules (global settings combined with the leave type's AppLeavePolicy row).</summary>
public sealed record LeaveRuleSettings
{
    // Short leave
    public double ShortLeaveMaximumHours { get; init; } = 2;
    public int ShortLeaveMaxPerMonth { get; init; } = 2;
    public bool AllowBackdatedShortLeave { get; init; }
    public int ShortLeaveMinAdvanceMinutes { get; init; }
    public TimeOnly ShiftStart { get; init; } = new(9, 30);
    public TimeOnly ShiftEnd { get; init; } = new(18, 30);

    // Full day
    public bool AllowBackdatedLeave { get; init; }
    public int LeaveMaxBackdatedDays { get; init; } = 3;
    public bool AllowChangeFromDate { get; init; } = true;
    public LeaveHolidayCalculationMode Mode { get; init; } = LeaveHolidayCalculationMode.WorkingDays;

    // Per leave type (AppLeavePolicy); null = no type-specific restriction
    public int? MaxDaysPerRequest { get; init; }
    public int MinAdvanceDays { get; init; }
    /// <summary>Type-level backdating switch; backdating needs BOTH this and AllowBackdatedLeave.</summary>
    public bool? PolicyAllowBackdated { get; init; }
    public int? PolicyBackdatedMaxDays { get; init; }
    public int? RequiresAttachmentAfterDays { get; init; }

    /// <summary>Builds the settings from AppSettings key/values (SettingKeys); missing/invalid values fall back to defaults.</summary>
    public static LeaveRuleSettings FromSettings(IReadOnlyDictionary<string, string> values)
    {
        var d = new LeaveRuleSettings();
        string? Get(string k) => values.TryGetValue(k, out var v) ? v : null;
        int Int(string k, int def) => int.TryParse(Get(k), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : def;
        double Dbl(string k, double def) => double.TryParse(Get(k), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def;
        bool Bool(string k, bool def) => bool.TryParse(Get(k), out var v) ? v : Get(k) switch { "1" => true, "0" => false, _ => def };
        TimeOnly Time(string k, TimeOnly def) => LeaveCalculator.TryParseTime(Get(k), out var t) ? t : def;

        return d with
        {
            ShortLeaveMaximumHours = Dbl(SettingKeys.ShortLeaveMaximumHours, d.ShortLeaveMaximumHours),
            ShortLeaveMaxPerMonth = Int(SettingKeys.ShortLeaveMaxPerMonth, d.ShortLeaveMaxPerMonth),
            AllowBackdatedShortLeave = Bool(SettingKeys.AllowBackdatedShortLeave, d.AllowBackdatedShortLeave),
            ShortLeaveMinAdvanceMinutes = Int(SettingKeys.ShortLeaveMinAdvanceMinutes, d.ShortLeaveMinAdvanceMinutes),
            ShiftStart = Time(SettingKeys.ShiftStartTime, d.ShiftStart),
            ShiftEnd = Time(SettingKeys.ShiftEndTime, d.ShiftEnd),
            AllowBackdatedLeave = Bool(SettingKeys.AllowBackdatedLeave, d.AllowBackdatedLeave),
            LeaveMaxBackdatedDays = Int(SettingKeys.LeaveMaxBackdatedDays, d.LeaveMaxBackdatedDays),
            AllowChangeFromDate = Bool(SettingKeys.AllowChangeFromDate, d.AllowChangeFromDate),
            Mode = LeaveCalculator.ParseMode(Get(SettingKeys.LeaveHolidayCalculationMode)),
        };
    }
}

/// <summary>Outcome of validating a new leave request. The server's computed values are authoritative.</summary>
public sealed record LeaveValidationResult
{
    public IReadOnlyList<LeaveValidationError> Errors { get; init; } = Array.Empty<LeaveValidationError>();
    public bool IsValid => Errors.Count == 0;
    public DateOnly From { get; init; }
    public DateOnly To { get; init; }
    public int CalendarDays { get; init; }
    public int WorkingDays { get; init; }
    /// <summary>Days chargeable per mode (full day only).</summary>
    public int? ChargeableDays { get; init; }
    /// <summary>Short leave only.</summary>
    public int? DurationMinutes { get; init; }
    public bool AttachmentRequired { get; init; }
    public IReadOnlyList<ExistingLeave> Overlaps { get; init; } = Array.Empty<ExistingLeave>();

    public bool Has(string code) => Errors.Any(e => e.Code == code);
}

/// <summary>
/// Leave request rules (design §4). Server authoritative; the app mirrors them for UX. Pure: the caller supplies
/// "today"/"now" in the employee's local time zone, the calendar, and the employee's existing requests.
/// </summary>
public static class LeaveRules
{
    /// <summary>
    /// Validates a full-day leave of <paramref name="days"/> days from <paramref name="from"/> and computes the To date.
    /// </summary>
    public static LeaveValidationResult ValidateFullDay(
        DateOnly from, int days, DateOnly todayLocal, LeaveCalendar calendar, LeaveRuleSettings s,
        IEnumerable<ExistingLeave>? existing, Guid? requestId = null)
    {
        var errors = new List<LeaveValidationError>();
        if (days < 1)
        {
            errors.Add(new(LeaveErrorCodes.DayCountInvalid, "Number of days must be at least 1."));
            return new LeaveValidationResult { Errors = errors, From = from, To = from };
        }
        if (days > LeaveCalculator.MaxSpanDays)
        {
            errors.Add(new(LeaveErrorCodes.TooManyDays, $"A leave request cannot exceed {LeaveCalculator.MaxSpanDays} days."));
            return new LeaveValidationResult { Errors = errors, From = from, To = from };
        }
        if (s.MaxDaysPerRequest is int max && max > 0 && days > max)
            errors.Add(new(LeaveErrorCodes.TooManyDays, $"At most {max} day(s) can be applied in one request for this leave type."));

        if (!s.AllowChangeFromDate && from != todayLocal)
            errors.Add(new(LeaveErrorCodes.FromDateLocked, "The From date must be today."));

        CheckTiming(from, todayLocal, s, errors);

        if (s.Mode == LeaveHolidayCalculationMode.WorkingDays && !calendar.IsWorkingDay(from))
            errors.Add(new(LeaveErrorCodes.FromDateNotWorkingDay,
                calendar.IsHoliday(from) ? "The From date is a holiday. Choose a working day." : "The From date is a weekly off. Choose a working day."));

        var toDate = LeaveCalculator.ToDate(from, days, s.Mode, calendar);
        if (toDate is null)
        {
            errors.Add(new(LeaveErrorCodes.ToDateUnresolvable, "The To date could not be calculated (no working days in range)."));
            return new LeaveValidationResult { Errors = errors, From = from, To = from };
        }
        var to = toDate.Value;
        var calendarDays = LeaveCalculator.CalendarDays(from, to);
        var workingDays = LeaveCalculator.WorkingDays(from, to, calendar);
        var chargeable = s.Mode == LeaveHolidayCalculationMode.CalendarDays ? calendarDays : workingDays;

        var candidate = new ExistingLeave(requestId ?? Guid.Empty, LeaveKind.FullDay, LeaveStatus.PendingApproval, from, to);
        var overlaps = FindOverlaps(candidate, existing);
        if (overlaps.Count > 0) errors.Add(OverlapError(overlaps));

        return new LeaveValidationResult
        {
            Errors = errors, From = from, To = to, CalendarDays = calendarDays, WorkingDays = workingDays,
            ChargeableDays = chargeable, Overlaps = overlaps,
            AttachmentRequired = s.RequiresAttachmentAfterDays is int a && a >= 0 && chargeable > a
        };
    }

    /// <summary>
    /// Validates a short leave on <paramref name="date"/> between <paramref name="fromTime"/> and <paramref name="toTime"/>.
    /// Short leave is a single-day leave within the shift window, at most ShortLeaveMaximumHours long, at most
    /// ShortLeaveMaxPerMonth per calendar month (active requests), not in the past unless AllowBackdatedShortLeave,
    /// and starting at least ShortLeaveMinAdvanceMinutes after now.
    /// </summary>
    public static LeaveValidationResult ValidateShort(
        DateOnly date, TimeOnly? fromTime, TimeOnly? toTime, DateTime nowLocal, LeaveRuleSettings s,
        IEnumerable<ExistingLeave>? existing, LeaveCalendar? calendar = null, Guid? requestId = null, DateOnly? toDate = null)
    {
        var errors = new List<LeaveValidationError>();
        var existingList = existing?.ToList() ?? new List<ExistingLeave>();

        if (toDate is DateOnly td && td != date)
            errors.Add(new(LeaveErrorCodes.ShortMultiDay, "Short leave must start and end on the same day."));

        if (fromTime is null || toTime is null)
        {
            errors.Add(new(LeaveErrorCodes.ShortTimeMissing, "From time and To time are required for short leave."));
            return new LeaveValidationResult { Errors = errors, From = date, To = date, CalendarDays = 1 };
        }
        var f = fromTime.Value;
        var t = toTime.Value;
        var minutes = LeaveCalculator.ShortLeaveMinutes(f, t);

        if (minutes <= 0)
            errors.Add(new(LeaveErrorCodes.ShortEndBeforeStart, "To time must be later than From time."));
        else
        {
            if (f < s.ShiftStart || t > s.ShiftEnd)
                errors.Add(new(LeaveErrorCodes.ShortOutsideShift,
                    $"Short leave must be within shift hours ({LeaveCalculator.FormatTime(s.ShiftStart)}–{LeaveCalculator.FormatTime(s.ShiftEnd)})."));
            var maxMinutes = (int)Math.Round(s.ShortLeaveMaximumHours * 60);
            if (maxMinutes > 0 && minutes > maxMinutes)
                errors.Add(new(LeaveErrorCodes.ShortTooLong, $"Short leave cannot be longer than {FormatHours(s.ShortLeaveMaximumHours)} hour(s)."));
        }

        if (calendar is not null && !calendar.IsWorkingDay(date))
            errors.Add(new(LeaveErrorCodes.ShortNonWorkingDay, "Short leave can only be applied on a working day."));

        // Timing: past start = backdated; future start must respect the advance notice.
        var start = date.ToDateTime(f);
        var today = DateOnly.FromDateTime(nowLocal);
        if (start < nowLocal)
        {
            if (!s.AllowBackdatedShortLeave)
                errors.Add(new(LeaveErrorCodes.ShortBackdatedNotAllowed, "Short leave cannot be applied for a time that has already passed."));
            else if (s.LeaveMaxBackdatedDays >= 0 && today.DayNumber - date.DayNumber > s.LeaveMaxBackdatedDays)
                errors.Add(new(LeaveErrorCodes.BackdatedTooFar, $"Leave can be applied at most {s.LeaveMaxBackdatedDays} day(s) back."));
        }
        else if (s.ShortLeaveMinAdvanceMinutes > 0 && start < nowLocal.AddMinutes(s.ShortLeaveMinAdvanceMinutes))
            errors.Add(new(LeaveErrorCodes.ShortAdvanceNoticeRequired,
                $"Short leave must be applied at least {s.ShortLeaveMinAdvanceMinutes} minute(s) in advance."));

        // Monthly limit (active short leaves of the same month, excluding this request on a replay)
        if (s.ShortLeaveMaxPerMonth > 0)
        {
            var used = existingList.Count(e => e.Kind == LeaveKind.Short && LeaveStatuses.IsActive(e.Status)
                                               && e.LeaveRequestId != requestId
                                               && e.From.Year == date.Year && e.From.Month == date.Month);
            if (used >= s.ShortLeaveMaxPerMonth)
                errors.Add(new(LeaveErrorCodes.ShortMonthlyLimit, $"Only {s.ShortLeaveMaxPerMonth} short leave(s) are allowed per month."));
        }

        var candidate = new ExistingLeave(requestId ?? Guid.Empty, LeaveKind.Short, LeaveStatus.PendingApproval, date, date, f, t);
        var overlaps = minutes > 0 ? FindOverlaps(candidate, existingList) : Array.Empty<ExistingLeave>();
        if (overlaps.Count > 0) errors.Add(OverlapError(overlaps));

        return new LeaveValidationResult
        {
            Errors = errors, From = date, To = date, CalendarDays = 1,
            WorkingDays = calendar is null || calendar.IsWorkingDay(date) ? 1 : 0,
            DurationMinutes = minutes, Overlaps = overlaps
        };
    }

    /// <summary>
    /// Active requests (PendingApproval / Approved / ClarificationRequired) of the employee that overlap the candidate.
    /// The candidate's own id is ignored (idempotent replay / edit).
    /// </summary>
    public static IReadOnlyList<ExistingLeave> FindOverlaps(ExistingLeave candidate, IEnumerable<ExistingLeave>? existing)
    {
        if (existing is null) return Array.Empty<ExistingLeave>();
        return existing
            .Where(e => LeaveStatuses.IsActive(e.Status))
            .Where(e => candidate.LeaveRequestId == Guid.Empty || e.LeaveRequestId != candidate.LeaveRequestId)
            .Where(e => Overlaps(candidate, e))
            .ToList();
    }

    /// <summary>
    /// True when two requests overlap. Dates are inclusive. Full day vs anything: date ranges intersect. Short vs short
    /// on the same date: time windows intersect (touching end/start, e.g. 10:00–11:00 and 11:00–12:00, do not overlap).
    /// A short leave without times is treated as the whole day.
    /// </summary>
    public static bool Overlaps(ExistingLeave a, ExistingLeave b)
    {
        if (a.From > b.To || b.From > a.To) return false;
        if (a.Kind == LeaveKind.Short && b.Kind == LeaveKind.Short
            && a.FromTime is TimeOnly af && a.ToTime is TimeOnly at && b.FromTime is TimeOnly bf && b.ToTime is TimeOnly bt)
            return af < bt && bf < at;
        return true;
    }

    /// <summary>
    /// Backdating / advance-notice checks for a full-day leave. Backdating requires the global AllowBackdatedLeave
    /// and (when set) the type policy; the stricter of the two maxima applies.
    /// </summary>
    private static void CheckTiming(DateOnly from, DateOnly today, LeaveRuleSettings s, List<LeaveValidationError> errors)
    {
        var diff = from.DayNumber - today.DayNumber;
        if (diff < 0)
        {
            var allowed = s.AllowBackdatedLeave && s.PolicyAllowBackdated != false;
            if (!allowed)
            {
                errors.Add(new(LeaveErrorCodes.BackdatedNotAllowed, "Leave cannot be applied for past dates."));
                return;
            }
            var maxBack = Math.Max(0, s.LeaveMaxBackdatedDays);
            if (s.PolicyBackdatedMaxDays is int p) maxBack = Math.Min(maxBack, Math.Max(0, p));
            if (-diff > maxBack)
                errors.Add(new(LeaveErrorCodes.BackdatedTooFar, $"Leave can be applied at most {maxBack} day(s) back."));
        }
        else if (s.MinAdvanceDays > 0 && diff < s.MinAdvanceDays)
            errors.Add(new(LeaveErrorCodes.AdvanceNoticeRequired, $"This leave type must be applied at least {s.MinAdvanceDays} day(s) in advance."));
    }

    private static LeaveValidationError OverlapError(IReadOnlyList<ExistingLeave> overlaps)
    {
        var o = overlaps[0];
        var when = o.From == o.To
            ? o.From.ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture)
            : $"{o.From.ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture)} to {o.To.ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture)}";
        if (o.Kind == LeaveKind.Short && o.FromTime is TimeOnly ft && o.ToTime is TimeOnly tt)
            when += $" {LeaveCalculator.FormatTime(ft)}–{LeaveCalculator.FormatTime(tt)}";
        return new(LeaveErrorCodes.Overlap, $"This leave overlaps an existing request ({when}).");
    }

    private static string FormatHours(double h) => h.ToString("0.##", CultureInfo.InvariantCulture);
}
