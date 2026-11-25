using System.Globalization;

namespace Orient.Mobile.Core;

/// <summary>Daily tracking window (TrackingDutyStartLocal / TrackingDutyEndLocal, local "HH:mm"). Pure logic.</summary>
public sealed class DutyWindow
{
    public TimeSpan StartLocal { get; }
    public TimeSpan EndLocal { get; }

    public DutyWindow(TimeSpan startLocal, TimeSpan endLocal)
    {
        StartLocal = startLocal;
        EndLocal = endLocal;
    }

    public static DutyWindow Parse(string? start, string? end) =>
        new(ParseTime(start, new TimeSpan(8, 0, 0)), ParseTime(end, new TimeSpan(21, 0, 0)));

    public static TimeSpan ParseTime(string? value, TimeSpan fallback) =>
        TimeSpan.TryParseExact(value?.Trim(), new[] { @"hh\:mm", @"h\:mm", @"hh\:mm\:ss" }, CultureInfo.InvariantCulture, out var t)
        && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1) ? t : fallback;

    /// <summary>True when the window crosses midnight (e.g. 20:00 → 06:00).</summary>
    public bool CrossesMidnight => EndLocal <= StartLocal;

    public bool Contains(DateTime local)
    {
        var t = local.TimeOfDay;
        return CrossesMidnight ? t >= StartLocal || t < EndLocal : t >= StartLocal && t < EndLocal;
    }

    /// <summary>The local end of the window that applies to a duty started at <paramref name="startedLocal"/>.</summary>
    public DateTime EndFor(DateTime startedLocal)
    {
        var day = startedLocal.Date;
        if (!CrossesMidnight)
        {
            // Started before today's end → today's end; started after (outside window) → end already passed.
            return day + EndLocal;
        }
        // Crossing midnight: if started after the start time, end is tomorrow; if before end (early morning), end is today.
        return startedLocal.TimeOfDay >= StartLocal ? day.AddDays(1) + EndLocal : day + EndLocal;
    }

    public bool HasExpired(DateTime startedLocal, DateTime nowLocal) => nowLocal >= EndFor(startedLocal);
}
