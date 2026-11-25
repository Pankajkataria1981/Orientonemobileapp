using System.Text.Json.Nodes;
using Orient.Application.Leave;
using Orient.Application.Security;
using Orient.Contracts;
using Orient.Domain;

namespace Orient.Tests.Unit;

// Fixed calendar used below: 2026-11-16 = Monday, 2026-11-22 = Sunday.

public class LeaveCalculatorTests
{
    private static DateOnly D(int month, int day) => new(2026, month, day);
    private static readonly LeaveCalendar SundayOff = LeaveCalendar.FromSettings("Sun", null);

    [Fact]
    public void Calendar_days_mode_counts_every_day()
    {
        Assert.Equal(D(11, 18), LeaveCalculator.ToDate(D(11, 16), 3, LeaveHolidayCalculationMode.CalendarDays, SundayOff));
        Assert.Equal(D(11, 22), LeaveCalculator.ToDate(D(11, 20), 3, LeaveHolidayCalculationMode.CalendarDays, SundayOff));
    }

    [Fact]
    public void Working_days_mode_skips_weekly_off()
    {
        // Fri 20, Sat 21, (Sun 22 off), Mon 23
        var to = LeaveCalculator.ToDate(D(11, 20), 3, LeaveHolidayCalculationMode.WorkingDays, SundayOff);
        Assert.Equal(D(11, 23), to);
        Assert.Equal(4, LeaveCalculator.CalendarDays(D(11, 20), to!.Value));
        Assert.Equal(3, LeaveCalculator.WorkingDays(D(11, 20), to.Value, SundayOff));
    }

    [Fact]
    public void Working_days_mode_skips_holidays_and_weekly_offs()
    {
        var cal = LeaveCalendar.FromSettings("Sat,Sun", new[] { D(11, 23) });
        // Fri 20 (1), Sat/Sun off, Mon 23 holiday, Tue 24 (2), Wed 25 (3)
        Assert.Equal(D(11, 25), LeaveCalculator.ToDate(D(11, 20), 3, LeaveHolidayCalculationMode.WorkingDays, cal));
        Assert.Equal(3, LeaveCalculator.ChargeableDays(D(11, 20), D(11, 25), LeaveHolidayCalculationMode.WorkingDays, cal));
        Assert.Equal(6, LeaveCalculator.ChargeableDays(D(11, 20), D(11, 25), LeaveHolidayCalculationMode.CalendarDays, cal));
    }

    [Fact]
    public void Single_day_and_invalid_counts()
    {
        Assert.Equal(D(11, 16), LeaveCalculator.ToDate(D(11, 16), 1, LeaveHolidayCalculationMode.WorkingDays, SundayOff));
        Assert.Null(LeaveCalculator.ToDate(D(11, 16), 0, LeaveHolidayCalculationMode.WorkingDays, SundayOff));
        var everyDayOff = new LeaveCalendar(Enum.GetValues<DayOfWeek>(), null);
        Assert.Null(LeaveCalculator.ToDate(D(11, 16), 1, LeaveHolidayCalculationMode.WorkingDays, everyDayOff));
        Assert.Equal(0, LeaveCalculator.CalendarDays(D(11, 18), D(11, 16)));
    }

    [Theory]
    [InlineData("Sun", new[] { DayOfWeek.Sunday })]
    [InlineData("sat, SUNDAY", new[] { DayOfWeek.Saturday, DayOfWeek.Sunday })]
    [InlineData("0;6", new[] { DayOfWeek.Sunday, DayOfWeek.Saturday })]
    [InlineData("", new DayOfWeek[0])]
    [InlineData("xx,Fri", new[] { DayOfWeek.Friday })]
    public void Weekly_off_parsing(string value, DayOfWeek[] expected) =>
        Assert.Equal(expected.ToHashSet(), LeaveCalendar.ParseWeeklyOffs(value).ToHashSet());

    [Fact]
    public void Short_leave_minutes_and_time_parsing()
    {
        Assert.True(LeaveCalculator.TryParseTime("09:30", out var a));
        Assert.True(LeaveCalculator.TryParseTime("11:00", out var b));
        Assert.Equal(90, LeaveCalculator.ShortLeaveMinutes(a, b));
        Assert.Equal(-90, LeaveCalculator.ShortLeaveMinutes(b, a));
        Assert.False(LeaveCalculator.TryParseTime("25:00", out _));
        Assert.Equal(LeaveHolidayCalculationMode.CalendarDays, LeaveCalculator.ParseMode("calendardays"));
        Assert.Equal(LeaveHolidayCalculationMode.WorkingDays, LeaveCalculator.ParseMode("bogus"));
    }
}

public class LeaveRulesTests
{
    private static DateOnly D(int month, int day) => new(2026, month, day);
    private static readonly DateOnly Today = new(2026, 11, 18); // Wednesday
    private static readonly LeaveCalendar Cal = LeaveCalendar.FromSettings("Sun", new[] { new DateOnly(2026, 11, 27) });
    private static readonly LeaveRuleSettings Defaults = new();

    private static ExistingLeave Full(DateOnly from, DateOnly to, LeaveStatus status = LeaveStatus.Approved, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), LeaveKind.FullDay, status, from, to);

    private static ExistingLeave Short(DateOnly date, int fh, int fm, int th, int tm, LeaveStatus status = LeaveStatus.PendingApproval) =>
        new(Guid.NewGuid(), LeaveKind.Short, status, date, date, new TimeOnly(fh, fm), new TimeOnly(th, tm));

    [Fact]
    public void Valid_full_day_leave_computes_to_date_and_counts()
    {
        var r = LeaveRules.ValidateFullDay(D(11, 20), 3, Today, Cal, Defaults, null);
        Assert.True(r.IsValid);
        Assert.Equal(D(11, 23), r.To);
        Assert.Equal(4, r.CalendarDays);
        Assert.Equal(3, r.WorkingDays);
        Assert.Equal(3, r.ChargeableDays);
    }

    [Fact]
    public void Day_count_must_be_positive() =>
        Assert.True(LeaveRules.ValidateFullDay(Today, 0, Today, Cal, Defaults, null).Has(LeaveErrorCodes.DayCountInvalid));

    [Fact]
    public void Backdated_leave_rules()
    {
        Assert.True(LeaveRules.ValidateFullDay(D(11, 17), 1, Today, Cal, Defaults, null).Has(LeaveErrorCodes.BackdatedNotAllowed));

        var allow = Defaults with { AllowBackdatedLeave = true, LeaveMaxBackdatedDays = 3 };
        Assert.True(LeaveRules.ValidateFullDay(D(11, 16), 1, Today, Cal, allow, null).IsValid);
        Assert.True(LeaveRules.ValidateFullDay(D(11, 14), 1, Today, Cal, allow, null).Has(LeaveErrorCodes.BackdatedTooFar));

        // type policy forbids even though global allows; policy max is stricter
        Assert.True(LeaveRules.ValidateFullDay(D(11, 17), 1, Today, Cal, allow with { PolicyAllowBackdated = false }, null).Has(LeaveErrorCodes.BackdatedNotAllowed));
        Assert.True(LeaveRules.ValidateFullDay(D(11, 16), 1, Today, Cal, allow with { PolicyBackdatedMaxDays = 1 }, null).Has(LeaveErrorCodes.BackdatedTooFar));
    }

    [Fact]
    public void From_date_on_weekly_off_or_holiday_is_rejected_in_working_days_mode_only()
    {
        var sunday = LeaveRules.ValidateFullDay(D(11, 22), 1, Today, Cal, Defaults, null);
        Assert.True(sunday.Has(LeaveErrorCodes.FromDateNotWorkingDay));
        Assert.True(LeaveRules.ValidateFullDay(D(11, 27), 1, Today, Cal, Defaults, null).Has(LeaveErrorCodes.FromDateNotWorkingDay));

        var calendarMode = LeaveRules.ValidateFullDay(D(11, 22), 2, Today, Cal, Defaults with { Mode = LeaveHolidayCalculationMode.CalendarDays }, null);
        Assert.True(calendarMode.IsValid);
        Assert.Equal(D(11, 23), calendarMode.To);
    }

    [Fact]
    public void Holiday_inside_range_extends_to_date()
    {
        // Thu 26 (1), Fri 27 holiday, Sat 28 (2)
        var r = LeaveRules.ValidateFullDay(D(11, 26), 2, Today, Cal, Defaults, null);
        Assert.True(r.IsValid);
        Assert.Equal(D(11, 28), r.To);
        Assert.Equal(2, r.WorkingDays);
        Assert.Equal(3, r.CalendarDays);
    }

    [Fact]
    public void Policy_limits_advance_notice_and_from_date_lock()
    {
        Assert.True(LeaveRules.ValidateFullDay(D(11, 19), 5, Today, Cal, Defaults with { MaxDaysPerRequest = 3 }, null).Has(LeaveErrorCodes.TooManyDays));
        Assert.True(LeaveRules.ValidateFullDay(D(11, 19), 1, Today, Cal, Defaults with { MinAdvanceDays = 2 }, null).Has(LeaveErrorCodes.AdvanceNoticeRequired));
        Assert.True(LeaveRules.ValidateFullDay(D(11, 20), 1, Today, Cal, Defaults with { MinAdvanceDays = 2 }, null).IsValid);
        Assert.True(LeaveRules.ValidateFullDay(D(11, 19), 1, Today, Cal, Defaults with { AllowChangeFromDate = false }, null).Has(LeaveErrorCodes.FromDateLocked));
        Assert.True(LeaveRules.ValidateFullDay(Today, 1, Today, Cal, Defaults with { AllowChangeFromDate = false }, null).IsValid);
    }

    [Fact]
    public void Attachment_required_after_n_days()
    {
        var s = Defaults with { RequiresAttachmentAfterDays = 2 };
        Assert.False(LeaveRules.ValidateFullDay(D(11, 19), 2, Today, Cal, s, null).AttachmentRequired);
        Assert.True(LeaveRules.ValidateFullDay(D(11, 19), 3, Today, Cal, s, null).AttachmentRequired);
    }

    [Fact]
    public void Full_day_overlap_is_inclusive_and_only_against_active_requests()
    {
        var existing = new[]
        {
            Full(D(11, 23), D(11, 24)),                                  // approved
            Full(D(11, 19), D(11, 19), LeaveStatus.Rejected),           // ignored
            Full(D(11, 20), D(11, 20), LeaveStatus.Cancelled),          // ignored
        };
        // 20..23 touches the approved one on its first day (inclusive)
        var r = LeaveRules.ValidateFullDay(D(11, 20), 3, Today, Cal, Defaults, existing);
        Assert.True(r.Has(LeaveErrorCodes.Overlap));
        Assert.Single(r.Overlaps);

        // 19..20 overlaps only rejected/cancelled ones
        Assert.True(LeaveRules.ValidateFullDay(D(11, 19), 2, Today, Cal, Defaults, existing).IsValid);
        // 25 is after the approved range
        Assert.True(LeaveRules.ValidateFullDay(D(11, 25), 1, Today, Cal, Defaults, existing).IsValid);
    }

    [Fact]
    public void Pending_and_clarification_requests_block_and_own_id_is_ignored()
    {
        var id = Guid.NewGuid();
        var pending = new[] { Full(D(11, 19), D(11, 19), LeaveStatus.ClarificationRequired, id) };
        Assert.True(LeaveRules.ValidateFullDay(D(11, 19), 1, Today, Cal, Defaults, pending).Has(LeaveErrorCodes.Overlap));
        Assert.True(LeaveRules.ValidateFullDay(D(11, 19), 1, Today, Cal, Defaults, pending, requestId: id).IsValid);
    }

    [Fact]
    public void Full_day_overlaps_existing_short_leave_and_vice_versa()
    {
        var shortLeave = new[] { Short(D(11, 24), 10, 0, 11, 0) };
        Assert.True(LeaveRules.ValidateFullDay(D(11, 23), 2, Today, Cal, Defaults, shortLeave).Has(LeaveErrorCodes.Overlap));

        var fullDay = new[] { Full(D(11, 23), D(11, 25)) };
        var now = new DateTime(2026, 11, 18, 8, 0, 0);
        Assert.True(LeaveRules.ValidateShort(D(11, 25), new TimeOnly(10, 0), new TimeOnly(11, 0), now, Defaults, fullDay).Has(LeaveErrorCodes.Overlap));
        Assert.True(LeaveRules.ValidateShort(D(11, 26), new TimeOnly(10, 0), new TimeOnly(11, 0), now, Defaults, fullDay).IsValid);
    }

    [Fact]
    public void Valid_short_leave_reports_duration()
    {
        var r = LeaveRules.ValidateShort(Today, new TimeOnly(14, 0), new TimeOnly(15, 30), new DateTime(2026, 11, 18, 10, 0, 0), Defaults, null, Cal);
        Assert.True(r.IsValid, string.Join("; ", r.Errors.Select(e => e.Code)));
        Assert.Equal(90, r.DurationMinutes);
        Assert.Equal(Today, r.To);
    }

    [Theory]
    [InlineData(11, 0, 10, 0, LeaveErrorCodes.ShortEndBeforeStart)]
    [InlineData(11, 0, 11, 0, LeaveErrorCodes.ShortEndBeforeStart)]
    [InlineData(8, 30, 10, 0, LeaveErrorCodes.ShortOutsideShift)]
    [InlineData(17, 30, 19, 0, LeaveErrorCodes.ShortOutsideShift)]
    [InlineData(11, 0, 13, 30, LeaveErrorCodes.ShortTooLong)]
    public void Short_leave_time_rules(int fh, int fm, int th, int tm, string code)
    {
        var r = LeaveRules.ValidateShort(D(11, 19), new TimeOnly(fh, fm), new TimeOnly(th, tm), new DateTime(2026, 11, 18, 8, 0, 0), Defaults, null);
        Assert.True(r.Has(code), string.Join("; ", r.Errors.Select(e => e.Code)));
    }

    [Fact]
    public void Exactly_max_hours_is_allowed() =>
        Assert.True(LeaveRules.ValidateShort(D(11, 19), new TimeOnly(10, 0), new TimeOnly(12, 0), new DateTime(2026, 11, 18, 8, 0, 0), Defaults, null).IsValid);

    [Fact]
    public void Short_leave_backdating_and_advance_notice()
    {
        var now = new DateTime(2026, 11, 18, 12, 0, 0);
        // started already today
        Assert.True(LeaveRules.ValidateShort(Today, new TimeOnly(11, 0), new TimeOnly(12, 0), now, Defaults, null).Has(LeaveErrorCodes.ShortBackdatedNotAllowed));
        // yesterday, allowed by setting
        var allow = Defaults with { AllowBackdatedShortLeave = true };
        Assert.True(LeaveRules.ValidateShort(D(11, 17), new TimeOnly(11, 0), new TimeOnly(12, 0), now, allow, null).IsValid);
        // too far back
        Assert.True(LeaveRules.ValidateShort(D(11, 10), new TimeOnly(11, 0), new TimeOnly(12, 0), now, allow, null).Has(LeaveErrorCodes.BackdatedTooFar));
        // advance notice of 60 min: 12:30 is too soon, 13:00 is fine
        var notice = Defaults with { ShortLeaveMinAdvanceMinutes = 60 };
        Assert.True(LeaveRules.ValidateShort(Today, new TimeOnly(12, 30), new TimeOnly(13, 30), now, notice, null).Has(LeaveErrorCodes.ShortAdvanceNoticeRequired));
        Assert.True(LeaveRules.ValidateShort(Today, new TimeOnly(13, 0), new TimeOnly(14, 0), now, notice, null).IsValid);
    }

    [Fact]
    public void Short_leave_monthly_limit_counts_active_requests_of_same_month()
    {
        var now = new DateTime(2026, 11, 18, 8, 0, 0);
        var existing = new[]
        {
            Short(D(11, 2), 10, 0, 11, 0, LeaveStatus.Approved),
            Short(D(11, 9), 10, 0, 11, 0, LeaveStatus.Rejected),        // not counted
            Short(D(10, 30), 10, 0, 11, 0, LeaveStatus.Approved),       // other month
        };
        Assert.True(LeaveRules.ValidateShort(D(11, 19), new TimeOnly(10, 0), new TimeOnly(11, 0), now, Defaults, existing).IsValid);

        var two = existing.Append(Short(D(11, 12), 15, 0, 16, 0, LeaveStatus.PendingApproval)).ToArray();
        Assert.True(LeaveRules.ValidateShort(D(11, 19), new TimeOnly(10, 0), new TimeOnly(11, 0), now, Defaults, two).Has(LeaveErrorCodes.ShortMonthlyLimit));
    }

    [Fact]
    public void Short_vs_short_overlap_uses_time_windows()
    {
        var now = new DateTime(2026, 11, 18, 8, 0, 0);
        var existing = new[] { Short(D(11, 19), 10, 0, 11, 0) };
        Assert.True(LeaveRules.ValidateShort(D(11, 19), new TimeOnly(10, 30), new TimeOnly(11, 30), now, Defaults, existing).Has(LeaveErrorCodes.Overlap));
        // touching windows do not overlap
        Assert.False(LeaveRules.ValidateShort(D(11, 19), new TimeOnly(11, 0), new TimeOnly(12, 0), now, Defaults, existing).Has(LeaveErrorCodes.Overlap));
        Assert.False(LeaveRules.ValidateShort(D(11, 20), new TimeOnly(10, 0), new TimeOnly(11, 0), now, Defaults, existing).Has(LeaveErrorCodes.Overlap));
    }

    [Fact]
    public void Short_leave_on_non_working_day_or_multi_day_or_missing_times()
    {
        var now = new DateTime(2026, 11, 18, 8, 0, 0);
        Assert.True(LeaveRules.ValidateShort(D(11, 22), new TimeOnly(10, 0), new TimeOnly(11, 0), now, Defaults, null, Cal).Has(LeaveErrorCodes.ShortNonWorkingDay));
        Assert.True(LeaveRules.ValidateShort(D(11, 19), new TimeOnly(10, 0), new TimeOnly(11, 0), now, Defaults, null, toDate: D(11, 20)).Has(LeaveErrorCodes.ShortMultiDay));
        Assert.True(LeaveRules.ValidateShort(D(11, 19), null, new TimeOnly(11, 0), now, Defaults, null).Has(LeaveErrorCodes.ShortTimeMissing));
    }

    [Fact]
    public void Settings_are_read_from_app_settings_with_defaults()
    {
        var s = LeaveRuleSettings.FromSettings(new Dictionary<string, string>
        {
            [SettingKeys.ShortLeaveMaximumHours] = "1.5",
            [SettingKeys.ShiftStartTime] = "10:00",
            [SettingKeys.AllowBackdatedLeave] = "true",
            [SettingKeys.LeaveHolidayCalculationMode] = "CalendarDays",
            [SettingKeys.ShortLeaveMaxPerMonth] = "not-a-number",
        });
        Assert.Equal(1.5, s.ShortLeaveMaximumHours);
        Assert.Equal(new TimeOnly(10, 0), s.ShiftStart);
        Assert.Equal(new TimeOnly(18, 30), s.ShiftEnd);
        Assert.True(s.AllowBackdatedLeave);
        Assert.Equal(LeaveHolidayCalculationMode.CalendarDays, s.Mode);
        Assert.Equal(2, s.ShortLeaveMaxPerMonth);
    }
}

public class LocationIntegrityAnalyzerTests
{
    private static readonly DateTime T0 = new(2026, 11, 18, 6, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = T0.AddHours(2);

    // ~111 m per 0.001 degree latitude
    private static LocationSample S(int seconds, double lat, double lon = 77.0, double? acc = 10, bool mock = false) =>
        new(Guid.NewGuid(), T0.AddSeconds(seconds), lat, lon, acc, mock);

    private static LocationIntegrityResult Run(LocationSample? previous = null, LocationIntegrityOptions? o = null, params LocationSample[] s) =>
        LocationIntegrityAnalyzer.Analyze(s, previous, Now, o);

    [Fact]
    public void Normal_movement_is_normal()
    {
        var r = Run(null, null, S(0, 28.6000), S(60, 28.6010), S(120, 28.6020), S(180, 28.6030));
        Assert.Equal(LocationIntegrityRisk.Normal, r.Risk);
        Assert.Empty(r.ReasonCodes);
        Assert.False(r.RaisesAlert);
    }

    [Fact]
    public void Single_mock_flag_is_at_most_suspicious_even_when_repeated()
    {
        var one = Run(null, null, S(0, 28.6000), S(60, 28.6010, mock: true));
        Assert.Equal(LocationIntegrityRisk.Suspicious, one.Risk);
        Assert.Equal(new[] { GpsIntegrityEventTypes.MockLocationFlag }, one.ReasonCodes);

        var many = Run(null, null, S(0, 28.6000, mock: true), S(60, 28.6010, mock: true), S(120, 28.6020, mock: true));
        Assert.Equal(LocationIntegrityRisk.Suspicious, many.Risk);
        Assert.Equal(3, many.Findings.Count);
    }

    [Fact]
    public void Mock_flag_ignored_when_detection_disabled() =>
        Assert.Equal(LocationIntegrityRisk.Normal,
            Run(null, new LocationIntegrityOptions { DetectMockLocation = false }, S(0, 28.6, mock: true)).Risk);

    [Fact]
    public void Impossible_speed_with_good_accuracy()
    {
        // ~11 km in 60 s ≈ 660 km/h
        var r = Run(null, null, S(0, 28.60), S(60, 28.70));
        Assert.Contains(GpsIntegrityEventTypes.ImpossibleSpeed, r.ReasonCodes);
        Assert.Equal(LocationIntegrityRisk.Suspicious, r.Risk);
    }

    [Fact]
    public void Plausible_speed_is_not_flagged()
    {
        // ~5.5 km in 5 min ≈ 67 km/h
        Assert.Equal(LocationIntegrityRisk.Normal, Run(null, null, S(0, 28.60), S(300, 28.65)).Risk);
    }

    [Fact]
    public void Jump_with_poor_accuracy_is_only_uncertain()
    {
        var r = Run(null, null, S(0, 28.60, acc: 10), S(30, 28.62, acc: 1500));
        Assert.Equal(new[] { GpsIntegrityEventTypes.SuspiciousJump }, r.ReasonCodes);
        Assert.Equal(LocationIntegrityRisk.Uncertain, r.Risk);
    }

    [Fact]
    public void Repeated_identical_fixes_need_the_configured_count()
    {
        var five = Enumerable.Range(0, 5).Select(i => S(i * 60, 28.6, acc: 12)).ToArray();
        Assert.Equal(new[] { GpsIntegrityEventTypes.RepeatedIdenticalFix }, Run(null, null, five).ReasonCodes);
        Assert.Equal(LocationIntegrityRisk.Uncertain, Run(null, null, five).Risk);

        Assert.Empty(Run(null, null, five.Take(4).ToArray()).ReasonCodes);

        // accuracy 0 (e.g. stored placeholder) does not count
        var zeroAcc = Enumerable.Range(0, 6).Select(i => S(i * 60, 28.6, acc: 0)).ToArray();
        Assert.Empty(Run(null, null, zeroAcc).ReasonCodes);
    }

    [Fact]
    public void Future_and_out_of_order_timestamps()
    {
        var future = Run(null, null, S(0, 28.6), new LocationSample(Guid.NewGuid(), Now.AddHours(1), 28.6001, 77, 10));
        Assert.Contains(GpsIntegrityEventTypes.TimestampInconsistent, future.ReasonCodes);

        var outOfOrder = Run(null, null, S(120, 28.6), S(60, 28.6001));
        Assert.Equal(new[] { GpsIntegrityEventTypes.TimestampInconsistent }, outOfOrder.ReasonCodes);
        Assert.Equal(LocationIntegrityRisk.Uncertain, outOfOrder.Risk);
    }

    [Fact]
    public void Previous_stored_fix_is_used_for_continuity()
    {
        var prev = S(0, 28.50);
        var r = Run(prev, null, S(60, 28.60), S(120, 28.6005));
        Assert.Contains(GpsIntegrityEventTypes.ImpossibleSpeed, r.ReasonCodes);
    }

    [Fact]
    public void Mock_plus_corroborating_signal_is_high_risk()
    {
        var r = Run(null, null, S(0, 28.60), S(60, 28.70, mock: true));
        Assert.Equal(new[] { GpsIntegrityEventTypes.MockLocationFlag, GpsIntegrityEventTypes.ImpossibleSpeed }, r.ReasonCodes);
        Assert.Equal(LocationIntegrityRisk.HighRisk, r.Risk);
        Assert.True(r.RaisesAlert);
        Assert.Equal("MockLocationFlag,ImpossibleSpeed", r.ReasonCodesText);
    }

    [Fact]
    public void Three_signals_require_manual_review()
    {
        var samples = new List<LocationSample> { S(0, 28.60) };
        samples.AddRange(Enumerable.Range(1, 5).Select(i => S(i * 60, 28.70, acc: 12, mock: true)));
        var r = Run(null, null, samples.ToArray());
        Assert.Equal(LocationIntegrityRisk.RequiresManualReview, r.Risk);
        Assert.Contains(GpsIntegrityEventTypes.RepeatedIdenticalFix, r.ReasonCodes);
    }

    [Theory]
    [InlineData(new string[0], LocationIntegrityRisk.Normal)]
    [InlineData(new[] { "SuspiciousJump" }, LocationIntegrityRisk.Uncertain)]
    [InlineData(new[] { "SuspiciousJump", "RepeatedIdenticalFix" }, LocationIntegrityRisk.Suspicious)]
    [InlineData(new[] { "MockLocationFlag" }, LocationIntegrityRisk.Suspicious)]
    [InlineData(new[] { "ImpossibleSpeed", "TimestampInconsistent" }, LocationIntegrityRisk.HighRisk)]
    [InlineData(new[] { "MockLocationFlag", "SuspiciousJump", "TimestampInconsistent" }, LocationIntegrityRisk.RequiresManualReview)]
    public void Combination_table(string[] codes, LocationIntegrityRisk expected) =>
        Assert.Equal(expected, LocationIntegrityAnalyzer.Combine(codes));

    [Fact]
    public void Empty_batch_is_normal() => Assert.Equal(LocationIntegrityRisk.Normal, Run().Risk);
}

public class AuditRedactorTests
{
    [Theory]
    [InlineData("password", true)]
    [InlineData("NewPassword", true)]
    [InlineData("PASSWORD_HASH", true)]
    [InlineData("refresh_token", true)]
    [InlineData("AccessToken", true)]
    [InlineData("clientSecret", true)]
    [InlineData("pin", true)]
    [InlineData("UserPin", true)]
    [InlineData("OTPCode", true)]
    [InlineData("otp", true)]
    [InlineData("CardNumber", true)]
    [InlineData("cardnumber", true)]
    [InlineData("card_no", true)]
    [InlineData("DOB", true)]
    [InlineData("DateOfBirth", true)]
    [InlineData("date_of_joining", true)]
    [InlineData("doj", true)]
    [InlineData("Shipping", false)]
    [InlineData("Mapping", false)]
    [InlineData("pincode", false)]
    [InlineData("Discard", false)]
    [InlineData("EmployeeCode", false)]
    [InlineData("Status", false)]
    [InlineData("", false)]
    public void Sensitive_key_detection(string key, bool expected) => Assert.Equal(expected, AuditRedactor.IsSensitiveKey(key));

    [Fact]
    public void Redacts_nested_objects_and_arrays_and_keeps_other_values()
    {
        const string json = """
        {
          "employeeCode": "E001",
          "Password": "hunter2",
          "profile": { "DateOfBirth": "1990-01-01", "name": "A", "inner": { "otp": "123456", "ok": 1 } },
          "cards": [ { "CardNumber": "9999", "month": 3 }, { "cardNumber": "8888" } ],
          "tokens": ["a", "b"],
          "mapping": { "pin": 1234 }
        }
        """;
        var result = JsonNode.Parse(AuditRedactor.Redact(json)!)!;

        Assert.Equal("E001", (string?)result["employeeCode"]);
        Assert.Equal(AuditRedactor.Mask, (string?)result["Password"]);
        Assert.Equal(AuditRedactor.Mask, (string?)result["profile"]!["DateOfBirth"]);
        Assert.Equal("A", (string?)result["profile"]!["name"]);
        Assert.Equal(AuditRedactor.Mask, (string?)result["profile"]!["inner"]!["otp"]);
        Assert.Equal(1, (int?)result["profile"]!["inner"]!["ok"]);
        // "cards" itself is a sensitive key (plural) => whole array masked
        Assert.Equal(AuditRedactor.Mask, (string?)result["cards"]);
        Assert.Equal(AuditRedactor.Mask, (string?)result["tokens"]);
        Assert.Equal(AuditRedactor.Mask, (string?)result["mapping"]!["pin"]);
        Assert.DoesNotContain("hunter2", result.ToJsonString());
        Assert.DoesNotContain("123456", result.ToJsonString());
    }

    [Fact]
    public void Redacts_inside_top_level_array()
    {
        var r = AuditRedactor.Redact("""[{"items":[{"Secret":"x","n":1}]}, 5, null]""")!;
        Assert.DoesNotContain("\"x\"", r);
        Assert.Contains(AuditRedactor.Mask, r);
        Assert.Contains("\"n\":1", r);
    }

    [Fact]
    public void Null_blank_and_invalid_input()
    {
        Assert.Null(AuditRedactor.Redact(null));
        Assert.Equal("  ", AuditRedactor.Redact("  "));
        Assert.Equal(AuditRedactor.UnparseableReplacement, AuditRedactor.Redact("password=hunter2"));
        Assert.Equal("\"plain\"", AuditRedactor.Redact("\"plain\""));
    }

    [Fact]
    public void Serialize_then_redact()
    {
        var json = AuditRedactor.SerializeAndRedact(new { EmployeeId = 7, NewPassword = "x", Device = new { PushToken = "abc", Model = "M" } })!;
        var node = JsonNode.Parse(json)!;
        Assert.Equal(7, (int?)node["employeeId"]);
        Assert.Equal(AuditRedactor.Mask, (string?)node["newPassword"]);
        Assert.Equal(AuditRedactor.Mask, (string?)node["device"]!["pushToken"]);
        Assert.Equal("M", (string?)node["device"]!["model"]);
        Assert.Null(AuditRedactor.SerializeAndRedact(null));
    }
}

public class EffectivePermissionsTests
{
    private static readonly DateTime Now = new(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc);
    private static RoleGrant Role(string name, bool active, params string[] perms) => new(name, active, perms);
    private static RoleGrant Role(string name, string scope, bool active = true) => new(name, active, Array.Empty<string>(), scope);

    [Fact]
    public void Nothing_is_granted_by_default() => Assert.Empty(EffectivePermissions.Compute(null, null, Now));

    [Fact]
    public void Union_of_active_role_grants_only()
    {
        var p = EffectivePermissions.Compute(new[]
        {
            Role("Employee", true, Permissions.MobileUse, Permissions.LeaveApply),
            Role("Supervisor", true, Permissions.LeaveApproveTeam),
            Role("HRManager", false, Permissions.LeaveAdmin),
        }, null, Now);
        Assert.Equal(new[] { Permissions.LeaveApply, Permissions.LeaveApproveTeam, Permissions.MobileUse }.ToHashSet(), p.ToHashSet());
    }

    [Fact]
    public void Unexpired_grant_override_adds_and_expired_is_ignored()
    {
        var roles = new[] { Role("Employee", true, Permissions.MobileUse) };
        var p = EffectivePermissions.Compute(roles, new[]
        {
            new PermissionOverride(Permissions.LeaveViewTeam, PermissionEffects.Grant, Now.AddDays(1)),
            new PermissionOverride(Permissions.BroadcastCreateAll, PermissionEffects.Grant, null),
            new PermissionOverride(Permissions.LeaveAdmin, PermissionEffects.Grant, Now.AddSeconds(-1)),
            new PermissionOverride(Permissions.AuditView, PermissionEffects.Grant, Now), // expires exactly now => expired
        }, Now);
        Assert.Contains(Permissions.LeaveViewTeam, p);
        Assert.Contains(Permissions.BroadcastCreateAll, p);
        Assert.DoesNotContain(Permissions.LeaveAdmin, p);
        Assert.DoesNotContain(Permissions.AuditView, p);
    }

    [Fact]
    public void Deny_wins_over_roles_grants_and_superadmin()
    {
        var roles = new[] { Role(Roles.SuperAdmin, true, Permissions.All) };
        var overrides = new[]
        {
            new PermissionOverride(Permissions.SalarySlipAdmin, PermissionEffects.Deny, null),
            new PermissionOverride(Permissions.LeaveAdmin, PermissionEffects.Grant, null),
            new PermissionOverride(Permissions.LeaveAdmin, PermissionEffects.Deny, Now.AddHours(1)),
        };
        var p = EffectivePermissions.Compute(roles, overrides, Now);
        Assert.DoesNotContain(Permissions.SalarySlipAdmin, p);
        Assert.DoesNotContain(Permissions.LeaveAdmin, p);
        Assert.Contains(Permissions.AccessManage, p);
        Assert.False(EffectivePermissions.Has(Permissions.SalarySlipAdmin, roles, overrides, Now));
    }

    [Fact]
    public void Expired_deny_no_longer_applies()
    {
        var roles = new[] { Role("Employee", true, Permissions.LeaveApply) };
        var p = EffectivePermissions.Compute(roles, new[] { new PermissionOverride(Permissions.LeaveApply, PermissionEffects.Deny, Now.AddMinutes(-5)) }, Now);
        Assert.Contains(Permissions.LeaveApply, p);
    }

    [Fact]
    public void Explain_reports_inherited_override_and_effective()
    {
        var roles = new[] { Role("Employee", true, Permissions.LeaveApply, Permissions.LeaveOwn) };
        var overrides = new[]
        {
            new PermissionOverride(Permissions.LeaveOwn, PermissionEffects.Deny),
            new PermissionOverride(Permissions.LeaveViewTeam, PermissionEffects.Grant),
        };
        var states = EffectivePermissions.Explain(new[] { Permissions.LeaveApply, Permissions.LeaveOwn, Permissions.LeaveViewTeam, Permissions.LeaveAdmin }, roles, overrides, Now)
            .ToDictionary(s => s.Code);
        Assert.Equal(new PermissionState(Permissions.LeaveApply, true, null, true), states[Permissions.LeaveApply]);
        Assert.Equal(new PermissionState(Permissions.LeaveOwn, true, "D", false), states[Permissions.LeaveOwn]);
        Assert.Equal(new PermissionState(Permissions.LeaveViewTeam, false, "G", true), states[Permissions.LeaveViewTeam]);
        Assert.Equal(new PermissionState(Permissions.LeaveAdmin, false, null, false), states[Permissions.LeaveAdmin]);
    }

    [Fact]
    public void Grantor_subset_rule()
    {
        var grantor = new HashSet<string> { Permissions.AccessManage, Permissions.LeaveApply };
        Assert.Equal(new[] { Permissions.LeaveAdmin }, EffectivePermissions.NotGrantable(new[] { Permissions.LeaveApply, Permissions.LeaveAdmin, Permissions.LeaveAdmin }, grantor, false));
        Assert.Empty(EffectivePermissions.NotGrantable(new[] { Permissions.LeaveAdmin }, grantor, true));
    }

    [Fact]
    public void Hash_is_order_independent_and_lower_hex()
    {
        var a = EffectivePermissions.Hash(new[] { "b", "a", "a" });
        Assert.Equal(a, EffectivePermissions.Hash(new[] { "a", "b" }));
        Assert.Equal(64, a.Length);
        Assert.Equal(a, a.ToLowerInvariant());
        Assert.NotEqual(a, EffectivePermissions.Hash(new[] { "a" }));
    }

    [Fact]
    public void Effective_data_scope_override_or_broadest_active_role()
    {
        Assert.Equal("dept", DataScopeRules.Effective(null, new[] { Role("A", "team"), Role("B", "dept"), Role("C", "all", active: false) }));
        Assert.Equal("self", DataScopeRules.Effective("SELF", new[] { Role("A", "all") }));
        Assert.Equal("all", DataScopeRules.Effective("bogus", new[] { Role("A", "all") }));
        Assert.Equal("self", DataScopeRules.Effective(null, Array.Empty<RoleGrant>()));
        Assert.Equal("team", DataScopeRules.Effective(" Team ", Array.Empty<string?>()));
        Assert.Null(DataScopeRules.Normalize("everyone"));
    }
}

public class AccessRegistryTests
{
    [Fact]
    public void Registry_and_permission_constants_match_one_to_one()
    {
        var codes = PermissionRegistry.All.Select(p => p.Code).ToList();
        Assert.Equal(codes.Count, codes.Distinct().Count());
        Assert.Equal(Permissions.All.Length, Permissions.All.Distinct().Count());
        Assert.Equal(Permissions.All.OrderBy(c => c), codes.OrderBy(c => c));
        Assert.Equal(PermissionRegistry.All.Count, PermissionRegistry.All.Select(p => p.SortOrder).Distinct().Count());
        Assert.All(PermissionRegistry.All, p => Assert.True(p.DisplayName.Length <= 64 && p.ActionName.Length <= 20 && p.Code.Length > 0));
    }

    [Theory]
    [InlineData("leave.approve.team", "Leave.ApproveTeam", true, false)]
    [InlineData("attendance.verify", "Attendance.Approve", false, false)]
    [InlineData("salaryslip.download", "SalarySlip.DownloadOwn", true, true)]
    [InlineData("salaryslip.import", "SalarySlip.Import", false, true)]
    [InlineData("broadcast.create.dept", "Broadcast.CreateDepartment", true, false)]
    [InlineData("access.manage", "Users.AssignPermissions", false, true)]
    [InlineData("tracking.view.all", "Tracking.ViewAll", false, true)]
    [InlineData("leave.admin", "Leave.Admin", false, true)]
    [InlineData("security.alerts", "Security.ViewAlerts", false, true)]
    [InlineData("fuel.own", "Fuel.View", true, false)]
    public void Registry_entries_follow_design_table(string code, string display, bool mobile, bool sensitive)
    {
        var p = PermissionRegistry.Find(code);
        Assert.NotNull(p);
        Assert.Equal(display, p.DisplayName);
        Assert.Equal(mobile, p.IsMobileFeature);
        Assert.Equal(sensitive, p.IsSensitive);
    }

    [Fact]
    public void Self_service_set_is_registered_and_mobile()
    {
        Assert.Equal(18, Permissions.SelfService.Length);
        Assert.All(Permissions.SelfService, c => Assert.True(PermissionRegistry.Find(c)?.IsMobileFeature));
    }

    [Fact]
    public void Menu_map_covers_every_key_once_with_known_permissions()
    {
        var keys = typeof(MenuKeys).GetFields().Select(f => (string)f.GetValue(null)!).ToHashSet();
        Assert.Equal(18, keys.Count);
        Assert.Equal(keys, MenuMap.All.Select(m => m.Key).ToHashSet());
        Assert.Equal(MenuMap.All.Count, MenuMap.All.Select(m => m.Order).Distinct().Count());
        Assert.All(MenuMap.All.SelectMany(m => m.RequiredAnyOf), c => Assert.True(PermissionRegistry.IsKnown(c), c));
        Assert.True(MenuMap.Find(MenuKeys.PendingUploads)!.AlwaysVisible);
        Assert.True(MenuMap.Find(MenuKeys.Settings)!.AlwaysVisible);
    }

    [Fact]
    public void Menu_visibility_follows_permissions()
    {
        var employee = Permissions.SelfService.Append(Permissions.MobileUse).ToHashSet();
        var keys = MenuMap.VisibleFor(employee).Select(m => m.Key).ToList();
        Assert.Contains(MenuKeys.LeaveApply, keys);
        Assert.Contains(MenuKeys.SalarySlips, keys);
        Assert.Contains(MenuKeys.Inbox, keys);
        Assert.DoesNotContain(MenuKeys.LeaveApprovals, keys);
        Assert.DoesNotContain(MenuKeys.BroadcastCreate, keys);
        Assert.DoesNotContain(MenuKeys.TeamTracking, keys);
        Assert.Equal(MenuKeys.Settings, keys[^1]);

        var nothing = MenuMap.VisibleFor(new HashSet<string>()).Select(m => m.Key).ToList();
        Assert.Equal(new[] { MenuKeys.PendingUploads, MenuKeys.Settings }, nothing);

        Assert.Contains(MenuMap.VisibleFor(new HashSet<string> { Permissions.BroadcastCreateDept }), m => m.Key == MenuKeys.BroadcastCreate);
    }

    [Fact]
    public void New_alert_types_have_design_values()
    {
        Assert.Equal(19, (short)AlertType.ConnectivityGap);
        Assert.Equal(20, (short)AlertType.GpsGapDuringDuty);
        Assert.Equal(21, (short)AlertType.LocationPermissionRevoked);
        Assert.Equal(22, (short)AlertType.SuspiciousLocationJump);
        Assert.Equal(23, (short)AlertType.SalarySlipAccessFailure);
        Assert.Equal(24, (short)AlertType.PermissionEscalation);
        Assert.Equal(25, (short)AlertType.LeavePendingTooLong);
        Assert.Equal(2, (byte)LeaveStatus.PendingApproval);
        Assert.Equal(6, (byte)LeaveStatus.ClarificationRequired);
        Assert.Equal(4, (byte)BroadcastDeliveryStatus.DeliveredToApp);
        Assert.Equal(5, (byte)LocationIntegrityRisk.RequiresManualReview);
    }

    [Fact]
    public void Enterprise_routes_follow_design()
    {
        Assert.Equal("api/v1/access/me", ApiRoutes.Access.Me);
        Assert.Equal("api/v1/access/roles/{roleId}/permissions", ApiRoutes.Access.RolePermissions);
        Assert.Equal("api/v1/leave/{id}/decision", ApiRoutes.Leave.Decision);
        Assert.Equal("api/v1/salary-slips/{id}/pdf", ApiRoutes.SalarySlips.Pdf);
        Assert.Equal("api/v1/broadcasts/inbox", ApiRoutes.Broadcasts.Inbox);
        Assert.Equal("api/v1/devices/push-token", ApiRoutes.Devices.PushToken);
        Assert.Equal("api/v1/security/alerts/{id}/resolve", ApiRoutes.Security.ResolveAlert);
    }

    [Fact]
    public void Heartbeat_and_sync_responses_stay_wire_compatible()
    {
        // Older payload without AccessVersion still deserialises; the new field is null.
        var old = System.Text.Json.JsonSerializer.Deserialize<DeviceHeartbeatResponse>("""{"settingsVersion":5,"forceLogout":false}""",
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        Assert.Null(old.AccessVersion);
        Assert.Equal(5, old.SettingsVersion);
        Assert.Null(new SyncStatusResponse().AccessVersion);
    }
}
