using System.Globalization;
using Orient.Domain;

namespace Orient.Application.Leave;

/// <summary>
/// Working calendar for leave calculations: weekly off days (WeeklyOffDays setting) + holidays applicable to the employee.
/// Pure and dependency-free (only Orient.Domain) so the mobile app can link the same source.
/// </summary>
public sealed class LeaveCalendar
{
    public IReadOnlySet<DayOfWeek> WeeklyOffs { get; }
    public IReadOnlySet<DateOnly> Holidays { get; }

    public LeaveCalendar(IEnumerable<DayOfWeek>? weeklyOffs, IEnumerable<DateOnly>? holidays)
    {
        WeeklyOffs = (weeklyOffs ?? Array.Empty<DayOfWeek>()).ToHashSet();
        Holidays = (holidays ?? Array.Empty<DateOnly>()).ToHashSet();
    }

    /// <summary>Default calendar: Sunday weekly off, no holidays.</summary>
    public static LeaveCalendar Default { get; } = new(new[] { DayOfWeek.Sunday }, null);

    public static LeaveCalendar FromSettings(string? weeklyOffDays, IEnumerable<DateOnly>? holidays) =>
        new(ParseWeeklyOffs(weeklyOffDays), holidays);

    public bool IsWeeklyOff(DateOnly date) => WeeklyOffs.Contains(date.DayOfWeek);
    public bool IsHoliday(DateOnly date) => Holidays.Contains(date);
    public bool IsWorkingDay(DateOnly date) => !IsWeeklyOff(date) && !IsHoliday(date);

    /// <summary>
    /// Parses "Sun", "Sat,Sun", "Saturday; Sunday", "0,6" (0 = Sunday). Unknown tokens are ignored; null/empty ⇒ no weekly off.
    /// </summary>
    public static IReadOnlySet<DayOfWeek> ParseWeeklyOffs(string? value)
    {
        var set = new HashSet<DayOfWeek>();
        if (string.IsNullOrWhiteSpace(value)) return set;
        foreach (var raw in value.Split(new[] { ',', ';', ' ', '|' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var t = raw.Trim();
            if (int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n is >= 0 and <= 6)
            {
                set.Add((DayOfWeek)n);
                continue;
            }
            if (t.Length < 3) continue;
            foreach (DayOfWeek d in Enum.GetValues(typeof(DayOfWeek)))
                if (d.ToString().StartsWith(t[..3], StringComparison.OrdinalIgnoreCase)) { set.Add(d); break; }
        }
        return set;
    }
}

/// <summary>Date / duration arithmetic for leave requests.</summary>
public static class LeaveCalculator
{
    /// <summary>Upper bound used to stop runaway loops (e.g. a calendar where every day is off).</summary>
    public const int MaxSpanDays = 366;

    /// <summary>
    /// To-date for a full-day leave of <paramref name="days"/> days starting at <paramref name="from"/>.
    /// CalendarDays: from + days - 1. WorkingDays: the date on which the days-th working day falls (weekly offs and
    /// holidays in between are inside the range but not counted). Returns null when days &lt; 1 or no such date exists
    /// within <see cref="MaxSpanDays"/>.
    /// </summary>
    public static DateOnly? ToDate(DateOnly from, int days, LeaveHolidayCalculationMode mode, LeaveCalendar calendar)
    {
        if (days < 1) return null;
        if (mode == LeaveHolidayCalculationMode.CalendarDays) return from.AddDays(days - 1);

        var counted = 0;
        for (var i = 0; i < MaxSpanDays; i++)
        {
            var d = from.AddDays(i);
            if (calendar.IsWorkingDay(d) && ++counted == days) return d;
        }
        return null;
    }

    /// <summary>Inclusive calendar day count (0 when to &lt; from).</summary>
    public static int CalendarDays(DateOnly from, DateOnly to) => to < from ? 0 : to.DayNumber - from.DayNumber + 1;

    /// <summary>Inclusive count of working days (not weekly off, not holiday) between from and to.</summary>
    public static int WorkingDays(DateOnly from, DateOnly to, LeaveCalendar calendar)
    {
        var n = 0;
        for (var d = from; d <= to; d = d.AddDays(1))
            if (calendar.IsWorkingDay(d)) n++;
        return n;
    }

    /// <summary>Days chargeable for the range in the given mode.</summary>
    public static int ChargeableDays(DateOnly from, DateOnly to, LeaveHolidayCalculationMode mode, LeaveCalendar calendar) =>
        mode == LeaveHolidayCalculationMode.CalendarDays ? CalendarDays(from, to) : WorkingDays(from, to, calendar);

    /// <summary>Short leave duration in minutes (negative or zero when to &lt;= from).</summary>
    public static int ShortLeaveMinutes(TimeOnly from, TimeOnly to) =>
        (int)Math.Round((to.ToTimeSpan() - from.ToTimeSpan()).TotalMinutes);

    /// <summary>Parses "HH:mm" or "H:mm" (also "HH:mm:ss") invariantly.</summary>
    public static bool TryParseTime(string? value, out TimeOnly time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        return TimeOnly.TryParseExact(value.Trim(), new[] { "HH:mm", "H:mm", "HH:mm:ss", "H:mm:ss" },
            CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
    }

    public static string FormatTime(TimeOnly t) => t.ToString("HH:mm", CultureInfo.InvariantCulture);

    public static LeaveHolidayCalculationMode ParseMode(string? value) =>
        Enum.TryParse<LeaveHolidayCalculationMode>(value?.Trim(), ignoreCase: true, out var m) && Enum.IsDefined(m)
            ? m : LeaveHolidayCalculationMode.WorkingDays;
}
