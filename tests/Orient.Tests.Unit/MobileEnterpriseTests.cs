using Orient.Application.Leave;
using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Core.Enterprise;

namespace Orient.Tests.Unit;

// Pure mobile logic of the enterprise modules (src/Orient.Mobile/Core/Enterprise, linked into this project).

public class MobileAccessRulesTests
{
    private static readonly DateTime Now = new(2026, 11, 18, 10, 0, 0, DateTimeKind.Utc);

    private static AccessSnapshot Snap(IEnumerable<string> perms, IEnumerable<MenuItemDto>? menu = null, DateTime? validUntil = null) =>
        new(7, perms.ToList(), "self", (menu ?? Array.Empty<MenuItemDto>()).ToList(), validUntil ?? Now.AddHours(72), Now);

    [Fact]
    public void No_snapshot_denies_everything_except_pending_uploads_and_settings()
    {
        Assert.Equal(AccessDecision.Denied, AccessRules.CanOpen(MenuKeys.Attendance, null, Now));
        Assert.Equal(AccessDecision.Denied, AccessRules.CanOpen(MenuKeys.LeaveApply, null, Now));
        Assert.Equal(AccessDecision.Allowed, AccessRules.CanOpen(MenuKeys.PendingUploads, null, Now));
        Assert.Equal(AccessDecision.Allowed, AccessRules.CanOpen(MenuKeys.Settings, null, Now));
        var menu = AccessRules.BuildMenu(null, true, Now, hindi: false);
        Assert.Equal(new[] { MenuKeys.PendingUploads, MenuKeys.Settings }, menu.Select(m => m.Key));
    }

    [Fact]
    public void Page_guard_follows_the_permission_map_any_of()
    {
        var s = Snap(new[] { Permissions.LeaveApply, Permissions.AttendanceMark });
        Assert.Equal(AccessDecision.Allowed, AccessRules.CanOpen(MenuKeys.LeaveApply, s, Now));
        Assert.Equal(AccessDecision.Allowed, AccessRules.CanOpen(MenuKeys.LeaveMine, s, Now));      // leave.own OR leave.apply
        Assert.Equal(AccessDecision.Allowed, AccessRules.CanOpen(MenuKeys.MyAttendance, s, Now));   // attendance.history OR attendance.mark
        Assert.Equal(AccessDecision.Denied, AccessRules.CanOpen(MenuKeys.LeaveApprovals, s, Now));
        Assert.Equal(AccessDecision.Denied, AccessRules.CanOpen(MenuKeys.SalarySlips, s, Now));
        Assert.Equal(AccessDecision.Denied, AccessRules.CanOpen("unknown_key", s, Now));
    }

    [Fact]
    public void Expired_snapshot_keeps_only_pending_settings_and_inbox()
    {
        var s = Snap(new[] { Permissions.LeaveApply, Permissions.BroadcastView, Permissions.AttendanceMark }, validUntil: Now.AddMinutes(-1));
        Assert.True(AccessRules.IsExpired(s, Now));
        Assert.Equal(AccessDecision.SnapshotExpired, AccessRules.CanOpen(MenuKeys.LeaveApply, s, Now));
        Assert.Equal(AccessDecision.SnapshotExpired, AccessRules.CanOpen(MenuKeys.Attendance, s, Now));
        Assert.Equal(AccessDecision.Allowed, AccessRules.CanOpen(MenuKeys.Inbox, s, Now));
        Assert.False(AccessRules.Has(Permissions.LeaveApply, s, Now));
        var keys = AccessRules.BuildMenu(s, true, Now, false).Select(m => m.Key).ToList();
        Assert.Equal(new[] { MenuKeys.Inbox, MenuKeys.PendingUploads, MenuKeys.Settings }, keys);
    }

    [Fact]
    public void Expired_snapshot_does_not_reopen_inbox_without_its_permission()
    {
        var s = Snap(new[] { Permissions.AttendanceMark }, validUntil: Now.AddMinutes(-1));
        Assert.Equal(AccessDecision.Denied, AccessRules.CanOpen(MenuKeys.Inbox, s, Now));
        Assert.DoesNotContain(AccessRules.BuildMenu(s, true, Now, false), m => m.Key == MenuKeys.Inbox);
    }

    [Fact]
    public void Untrusted_clock_counts_as_expired()
    {
        var s = Snap(new[] { Permissions.LeaveApply });
        Assert.True(AccessRules.IsExpired(s, null));
        Assert.Equal(AccessDecision.SnapshotExpired, AccessRules.CanOpen(MenuKeys.LeaveApply, s, null));
    }

    [Fact]
    public void Dynamic_menu_uses_server_order_titles_and_badges_but_never_exceeds_permissions()
    {
        var menu = new[]
        {
            new MenuItemDto { Key = MenuKeys.LeaveApprovals, TitleEn = "Approve", TitleHi = "स्वीकृति", Order = 5, Badge = 3 },
            new MenuItemDto { Key = MenuKeys.LeaveApply, TitleEn = "Leave", TitleHi = "", Order = 1 },
            new MenuItemDto { Key = MenuKeys.SalarySlips, TitleEn = "Salary", Order = 2 },   // not permitted ⇒ dropped
            new MenuItemDto { Key = "future_feature", TitleEn = "X", Order = 3 },           // unknown ⇒ dropped
        };
        var s = Snap(new[] { Permissions.LeaveApply, Permissions.LeaveApproveTeam }, menu);
        var en = AccessRules.BuildMenu(s, dynamicMenuEnabled: true, Now, hindi: false);
        Assert.Equal(new[] { MenuKeys.LeaveApply, MenuKeys.LeaveApprovals, MenuKeys.PendingUploads, MenuKeys.Settings }, en.Select(e => e.Key));
        Assert.Equal("Approve", en[1].Title);
        Assert.Equal(3, en[1].Badge);
        Assert.Equal("leaveapprovals", en[1].Route);
        var hi = AccessRules.BuildMenu(s, true, Now, hindi: true);
        Assert.Equal("स्वीकृति", hi[1].Title);
        Assert.Equal(MenuMap.Find(MenuKeys.LeaveApply)!.TitleHi, hi[0].Title); // empty server Hindi ⇒ app's Hindi title
    }

    [Fact]
    public void Static_menu_when_dynamic_menu_is_disabled()
    {
        var s = Snap(new[] { Permissions.AttendanceMark, Permissions.DutyStart }, new[] { new MenuItemDto { Key = MenuKeys.Attendance, Order = 99 } });
        var keys = AccessRules.BuildMenu(s, dynamicMenuEnabled: false, Now, false).Select(e => e.Key).ToList();
        // attendance.mark also opens My Attendance (any-of in MenuMap); the server menu's order is ignored here.
        Assert.Equal(new[] { MenuKeys.Attendance, MenuKeys.MyAttendance, MenuKeys.Duty, MenuKeys.PendingUploads, MenuKeys.Settings }, keys);
    }

    [Fact]
    public void Legacy_server_shows_the_classic_menu_and_never_expires()
    {
        var legacy = new AccessSnapshot(0, Array.Empty<string>(), "self", Array.Empty<MenuItemDto>(), DateTime.MaxValue, Now, LegacyServer: true);
        Assert.False(AccessRules.IsExpired(legacy, null));
        Assert.Equal(AccessDecision.Allowed, AccessRules.CanOpen(MenuKeys.Fuel, legacy, Now));
        Assert.Equal(MenuMap.All.Count, AccessRules.BuildMenu(legacy, true, Now, false).Count);
        Assert.True(AccessRules.NeedsRefresh(legacy, null)); // try access/me again on every chance
    }

    [Fact]
    public void Refresh_is_needed_when_the_server_version_differs_or_nothing_is_cached()
    {
        var s = Snap(new[] { Permissions.LeaveApply });
        Assert.True(AccessRules.NeedsRefresh(null, null));
        Assert.False(AccessRules.NeedsRefresh(s, null));   // older server: no version in heartbeat
        Assert.False(AccessRules.NeedsRefresh(s, 7));
        Assert.True(AccessRules.NeedsRefresh(s, 8));
        Assert.False(AccessRules.RecheckDue(s, Now.AddMinutes(10), 15));
        Assert.True(AccessRules.RecheckDue(s, Now.AddMinutes(15), 15));
    }
}

public class MobileConnectivityTrackerTests
{
    private static readonly DateTime T0 = new(2026, 11, 18, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void First_observation_is_only_a_baseline()
    {
        var t = new ConnectivityTracker();
        Assert.Empty(t.Observe(new NetworkObservation(false, false, false, "none")));
    }

    [Fact]
    public void Transitions_produce_facts_never_causes()
    {
        var t = new ConnectivityTracker();
        t.Observe(new NetworkObservation(true, true, true, "wifi"));
        var lost = t.Observe(new NetworkObservation(false, true, false, "cellular"));
        Assert.Equal(new[] { ConnectivityEventTypes.WifiDisconnected, ConnectivityEventTypes.InternetUnavailable }, lost.Select(c => c.EventType));
        var back = t.Observe(new NetworkObservation(false, false, false, "none"));
        Assert.Equal(new[] { ConnectivityEventTypes.MobileDataLost }, back.Select(c => c.EventType));
        var restored = t.Observe(new NetworkObservation(false, true, true, "cellular"));
        Assert.Equal(new[] { ConnectivityEventTypes.MobileDataRestored, ConnectivityEventTypes.InternetRestored }, restored.Select(c => c.EventType));
        Assert.Equal(ConnectivityEventTypes.LossDisplayText, ConnectivityTracker.DisplayText(ConnectivityEventTypes.MobileDataLost));
        Assert.DoesNotContain("switched off", ConnectivityTracker.DisplayText(ConnectivityEventTypes.MobileDataLost), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Api_failures_are_throttled_per_type_and_rearmed_by_success()
    {
        var t = new ConnectivityTracker();
        t.Observe(new NetworkObservation(true, false, true, "wifi"));
        Assert.Equal(ConnectivityEventTypes.ServerUnreachable, t.ApiFailure(true, "Timeout", T0)!.EventType);
        Assert.Null(t.ApiFailure(true, "Timeout", T0.AddMinutes(1)));
        Assert.Equal(ConnectivityEventTypes.ApiConnectionFailed, t.ApiFailure(false, "HTTP 503", T0.AddMinutes(1))!.EventType);
        Assert.NotNull(t.ApiFailure(true, "Timeout", T0.AddMinutes(6)));
        t.ApiSucceeded();
        Assert.NotNull(t.ApiFailure(true, "Timeout", T0.AddMinutes(7)));
    }

    [Fact]
    public void Sync_delay_reported_once_until_a_successful_sync()
    {
        var t = new ConnectivityTracker();
        var th = TimeSpan.FromMinutes(30);
        Assert.Null(t.CheckSyncDelay(0, null, T0, th));                       // nothing pending
        Assert.Null(t.CheckSyncDelay(3, T0.AddMinutes(-10), T0, th));         // recent success
        Assert.Equal(ConnectivityEventTypes.SyncDelayed, t.CheckSyncDelay(3, T0.AddMinutes(-31), T0, th)!.EventType);
        Assert.Null(t.CheckSyncDelay(3, T0.AddMinutes(-60), T0.AddMinutes(29), th));
        t.SyncSucceeded();
        Assert.NotNull(t.CheckSyncDelay(1, T0.AddMinutes(-31), T0, th));
    }
}

public class MobileGpsIntegrityMonitorTests
{
    private static LocationStateObservation Ok(double acc = 15) => new(true, true, true, false, true, acc, 28.6, 77.2);

    [Fact]
    public void Permission_revoked_is_reported_with_user_permission_cause()
    {
        var m = new GpsIntegrityMonitor();
        Assert.Empty(m.Observe(Ok(), 100));
        var c = Assert.Single(m.Observe(Ok() with { FinePermission = false, FixRecent = false, LastAccuracyMeters = null }, 100));
        Assert.Equal(GpsIntegrityEventTypes.PermissionRevoked, c.EventType);
        Assert.Equal(GpsIntegrityCause.UserPermission, c.Cause);
        Assert.True(c.IsLoss);
        Assert.Null(c.Latitude);
    }

    [Fact]
    public void Location_services_off_is_a_device_setting_and_reported_once()
    {
        var m = new GpsIntegrityMonitor();
        m.Observe(Ok(), 100);
        var off = Ok() with { LocationServicesOn = false, FixRecent = false };
        var c = Assert.Single(m.Observe(off, 100));
        Assert.Equal(GpsIntegrityEventTypes.LocationServiceOff, c.EventType);
        Assert.Equal(GpsIntegrityCause.DeviceSetting, c.Cause);
        Assert.Empty(m.Observe(off, 100)); // no repeats while the state persists
    }

    [Fact]
    public void Missing_fix_never_claims_a_cause_and_restore_carries_the_real_fix()
    {
        var m = new GpsIntegrityMonitor();
        m.Observe(Ok(), 100);
        var lost = Assert.Single(m.Observe(Ok() with { FixRecent = false, Latitude = null, Longitude = null, LastAccuracyMeters = null }, 100));
        Assert.Equal(GpsIntegrityEventTypes.FixUnavailable, lost.EventType);
        Assert.Equal(GpsIntegrityCause.Unknown, lost.Cause);
        Assert.True(m.LocationLost);
        var restored = Assert.Single(m.Observe(Ok(), 100));
        Assert.Equal(GpsIntegrityEventTypes.LocationRestored, restored.EventType);
        Assert.Equal(28.6, restored.Latitude);
        Assert.False(m.LocationLost);
    }

    [Fact]
    public void Background_restriction_and_low_accuracy_are_indicators_not_losses()
    {
        var m = new GpsIntegrityMonitor();
        m.Observe(Ok(), 100);
        var r = Assert.Single(m.Observe(Ok() with { BackgroundRestricted = true }, 100));
        Assert.Equal(GpsIntegrityEventTypes.BackgroundRestricted, r.EventType);
        Assert.Equal(GpsIntegrityCause.BackgroundRestriction, r.Cause);
        Assert.False(r.IsLoss);
        var low = Assert.Single(m.Observe(Ok(250) with { BackgroundRestricted = true }, 100));
        Assert.Equal(GpsIntegrityEventTypes.AccuracyLow, low.EventType);
        Assert.Empty(m.Observe(Ok(300) with { BackgroundRestricted = true }, 100));
        Assert.Empty(m.Observe(Ok(20) with { BackgroundRestricted = true }, 100));
        Assert.Single(m.Observe(Ok(400) with { BackgroundRestricted = true }, 100));
        var noFix = Assert.Single(m.Observe(Ok() with { BackgroundRestricted = true, FixRecent = false }, 100));
        Assert.Equal(GpsIntegrityCause.Unknown, noFix.Cause);
        Assert.Equal(GpsIntegrityEventTypes.BackgroundRestricted, noFix.ReasonCodes);
    }

    [Fact]
    public void Background_permission_revoked_is_reported_but_not_a_loss()
    {
        var m = new GpsIntegrityMonitor();
        m.Observe(Ok(), 100);
        var c = Assert.Single(m.Observe(Ok() with { BackgroundPermission = false }, 100));
        Assert.Equal(GpsIntegrityEventTypes.PermissionRevoked, c.EventType);
        Assert.Equal("BackgroundLocation", c.ReasonCodes);
        Assert.False(c.IsLoss);
    }

    [Fact]
    public void Denied_at_start_is_reported_as_permission_denied()
    {
        var m = new GpsIntegrityMonitor();
        var c = Assert.Single(m.Observe(new LocationStateObservation(false, false, true, false, false), 100));
        Assert.Equal(GpsIntegrityEventTypes.PermissionDenied, c.EventType);
    }
}

public class MobileEventIngestTests
{
    [Fact]
    public void Accepted_and_duplicate_are_synced_rejected_kept_unanswered_retried()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid(), d = Guid.NewGuid(), e = Guid.NewGuid();
        var resp = new EventIngestResponse
        {
            Items = new[]
            {
                new EventIngestItemResult { EventId = a, Outcome = IngestOutcomes.Accepted },
                new EventIngestItemResult { EventId = b, Outcome = "DUPLICATE" },
                new EventIngestItemResult { EventId = c, Outcome = IngestOutcomes.Rejected, Code = "VALIDATION_FAILED", Message = "Bad type" },
                new EventIngestItemResult { EventId = e, Outcome = "something-new" },
            }
        };
        var r = EventIngestReconciler.Reconcile(new[] { a, b, c, d, e }, resp);
        Assert.Equal(new[] { a, b }, r.Synced);
        var rej = Assert.Single(r.Rejected);
        Assert.Equal(c, rej.EventId);
        Assert.Equal("VALIDATION_FAILED", rej.Code);
        Assert.Equal(new[] { d, e }, r.Unanswered);
    }

    [Fact]
    public void Null_response_retries_everything()
    {
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var r = EventIngestReconciler.Reconcile(ids, null);
        Assert.Empty(r.Synced);
        Assert.Equal(ids, r.Unanswered);
    }

    [Fact]
    public void Batches_preserve_order_and_size()
    {
        var batches = EventIngestReconciler.Batches(Enumerable.Range(1, 250), 100).ToList();
        Assert.Equal(new[] { 100, 100, 50 }, batches.Select(b => b.Count));
        Assert.Equal(101, batches[1][0]);
    }
}

public class MobileDeviceIndicatorTests
{
    [Fact]
    public void Clean_device_has_no_indicators()
    {
        Assert.Empty(DeviceIndicators.Evaluate(new DeviceProbe(Array.Empty<string>(), "release-keys", false, "user", false, false, false)));
    }

    [Fact]
    public void Root_heuristics_are_reported_as_indicators_only()
    {
        var list = DeviceIndicators.Evaluate(new DeviceProbe(new[] { "/system/xbin/su" }, "test-keys", true, "userdebug", true, true, true));
        Assert.Equal(new[] { DeviceSecurityEventTypes.RootIndicator, DeviceSecurityEventTypes.DeveloperOptionsOn, DeviceSecurityEventTypes.DebuggerAttached },
            list.Select(i => i.EventType));
        Assert.All(list, i => Assert.Contains("Indicator only", i.Details));
        Assert.Contains("ro.debuggable=1", list[0].Details);
        Assert.Contains("USB debugging", list[1].Details);
        Assert.Equal(DeviceIndicators.Fingerprint(list), DeviceIndicators.Fingerprint(list.Reverse()));
    }
}

public class MobileSalarySlipLogicTests
{
    private static readonly DateTime Now = new(2026, 11, 18, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Grant_expires_and_is_wiped()
    {
        var g = new SalaryGrantHolder();
        Assert.Null(g.Get(Now));
        g.Set("abc", Now.AddMinutes(10), Now);
        Assert.Equal("abc", g.Get(Now.AddMinutes(9)));
        Assert.Null(g.Get(Now.AddMinutes(10)));
        Assert.Null(g.Get(Now)); // once expired it is gone
        g.Set("def", null, Now);
        Assert.Equal("def", g.Get(Now.AddMinutes(9)));
        Assert.Null(g.Get(Now.Add(SalaryGrantHolder.FallbackLifetime)));
        g.Set("x", Now.AddHours(1), Now);
        g.Clear();
        Assert.Null(g.Get(Now));
    }

    [Fact]
    public void Months_are_newest_first_with_availability()
    {
        var slips = new[]
        {
            new SalarySlipDto { SalarySlipId = 1, SalaryYear = 2026, SalaryMonth = 10, FileStatus = SalarySlipFileStatus.Available },
            new SalarySlipDto { SalarySlipId = 2, SalaryYear = 2026, SalaryMonth = 9, FileStatus = SalarySlipFileStatus.Available },
        };
        var rows = SalarySlipMonths.Build(3, new DateTime(2026, 11, 18), slips);
        Assert.Equal(new[] { (2026, 11), (2026, 10), (2026, 9) }, rows.Select(r => (r.Year, r.Month)));
        Assert.False(rows[0].Available);
        Assert.True(rows[1].Available);
        Assert.Equal(2, rows[2].Slip!.SalarySlipId);
        Assert.Equal("SalarySlip_2026-09.pdf", SalarySlipMonths.FileName(2026, 9));
    }

    [Fact]
    public void Pdf_magic_is_checked()
    {
        Assert.True(SalarySlipMonths.LooksLikePdf("%PDF-1.7"u8));
        Assert.False(SalarySlipMonths.LooksLikePdf("<html>"u8));
    }
}

public class MobileInboxFilterTests
{
    private static readonly DateTime Now = new(2026, 11, 18, 10, 0, 0, DateTimeKind.Utc);

    private static InboxMessage M(string title, BroadcastPriority p, bool read = false, bool ack = false, bool requireAck = false, int ageMin = 0, string cat = "GEN") =>
        new(Guid.NewGuid(), title, "body " + title, "HR", cat, p, requireAck, Now.AddMinutes(-ageMin), null, read, ack);

    [Fact]
    public void Unacknowledged_emergency_comes_first_then_newest()
    {
        var list = new[] { M("old", BroadcastPriority.Normal, ageMin: 50), M("new", BroadcastPriority.Normal, ageMin: 1), M("sos", BroadcastPriority.Emergency, read: true, requireAck: true, ageMin: 90) };
        Assert.Equal(new[] { "sos", "new", "old" }, InboxFilter.Apply(list, new InboxQuery(), Now).Select(m => m.Title));
    }

    [Fact]
    public void Filters_and_search()
    {
        var list = new[] { M("Safety drill", BroadcastPriority.Important, cat: "SAFETY"), M("Holiday", BroadcastPriority.Normal, read: true), M("Payroll", BroadcastPriority.Normal) };
        Assert.Equal(new[] { "Safety drill" }, InboxFilter.Apply(list, new InboxQuery(Priority: BroadcastPriority.Important), Now).Select(m => m.Title));
        Assert.Equal(new[] { "Safety drill" }, InboxFilter.Apply(list, new InboxQuery(CategoryCode: "safety"), Now).Select(m => m.Title));
        Assert.Equal(2, InboxFilter.Apply(list, new InboxQuery(UnreadOnly: true), Now).Count);
        Assert.Equal(new[] { "Holiday" }, InboxFilter.Apply(list, new InboxQuery(Search: "holi"), Now).Select(m => m.Title));
        Assert.Equal(2, InboxFilter.UnreadCount(list));
    }

    [Fact]
    public void Acknowledged_emergency_no_longer_needs_attention()
    {
        Assert.True(InboxFilter.NeedsAttention(M("a", BroadcastPriority.Emergency, read: true, requireAck: true)));
        Assert.False(InboxFilter.NeedsAttention(M("a", BroadcastPriority.Emergency, read: true, ack: true, requireAck: true)));
        Assert.False(InboxFilter.NeedsAttention(M("a", BroadcastPriority.Emergency, read: true)));
        Assert.False(InboxFilter.NeedsAttention(M("a", BroadcastPriority.Important)));
    }
}

public class MobileLeaveFormLogicTests
{
    private static readonly IReadOnlyList<LeaveTypeDto> Types = new[]
    {
        new LeaveTypeDto { LeaveTypeId = 1, Code = "CL" }, new LeaveTypeDto { LeaveTypeId = 2, Code = "SL" }, new LeaveTypeDto { LeaveTypeId = 6, Code = "SHL" }
    };

    [Fact]
    public void Category_defaults_from_purpose_and_short_leave_uses_SHL()
    {
        var medical = new LeavePurposeDto { PurposeId = 1, DefaultLeaveTypeId = 2 };
        Assert.Equal(2, LeaveFormLogic.DefaultLeaveType(medical, LeaveKind.FullDay, Types));
        Assert.Equal(6, LeaveFormLogic.DefaultLeaveType(medical, LeaveKind.Short, Types));
        Assert.Equal(1, LeaveFormLogic.DefaultLeaveType(new LeavePurposeDto { DefaultLeaveTypeId = 6 }, LeaveKind.FullDay, Types)); // SHL never for full day
        Assert.Equal(1, LeaveFormLogic.DefaultLeaveType(null, LeaveKind.FullDay, Types));
        Assert.DoesNotContain(LeaveFormLogic.TypesFor(LeaveKind.FullDay, Types), t => t.Code == "SHL");
        Assert.Null(LeaveFormLogic.DefaultLeaveType(null, LeaveKind.FullDay, Array.Empty<LeaveTypeDto>()));
    }

    [Fact]
    public void Masters_drive_the_shared_rules_and_calendar()
    {
        var m = new LeaveMastersResponse
        {
            Settings = new LeaveSettingsDto { WeeklyOffDays = "Sun", ShiftStartTime = "10:00", ShiftEndTime = "19:00", LeaveHolidayCalculationMode = "WorkingDays", AllowChangeFromDate = false },
            Holidays = new[] { new HolidayDto { DateLocal = new DateTime(2026, 11, 23) } }
        };
        var cal = LeaveFormLogic.CalendarFor(m);
        var rules = LeaveFormLogic.RulesFor(m.Settings, new LeavePolicyDto { LeaveTypeId = 1, MaxDaysPerRequest = 5, RequiresAttachmentAfterDays = 2 });
        Assert.Equal(new TimeOnly(10, 0), rules.ShiftStart);
        Assert.Equal(5, rules.MaxDaysPerRequest);
        // Fri 20, Sat 21, Sun 22 off, Mon 23 holiday, Tue 24 ⇒ 3 working days end on Tue 24
        var today = new DateOnly(2026, 11, 20);
        var r = LeaveRules.ValidateFullDay(today, 3, today, cal, rules, null);
        Assert.True(r.IsValid);
        Assert.Equal(new DateOnly(2026, 11, 24), r.To);
        Assert.True(r.AttachmentRequired);
        Assert.True(LeaveRules.ValidateFullDay(today.AddDays(1), 1, today, cal, rules, null).Has(LeaveErrorCodes.FromDateLocked));
    }

    [Fact]
    public void Local_pending_requests_block_overlaps_offline()
    {
        var id = Guid.NewGuid();
        var existing = LeaveFormLogic.ToExisting(id, LeaveKind.Short, LeaveStatus.PendingApproval, new DateTime(2026, 11, 20), new DateTime(2026, 11, 20), "10:00", "11:00");
        Assert.Equal(new TimeOnly(10, 0), existing.FromTime);
        var rules = new LeaveRuleSettings();
        var r = LeaveRules.ValidateShort(new DateOnly(2026, 11, 20), new TimeOnly(10, 30), new TimeOnly(11, 30), new DateTime(2026, 11, 20, 8, 0, 0), rules, new[] { existing });
        Assert.True(r.Has(LeaveErrorCodes.Overlap));
    }

    [Fact]
    public void Action_state_and_remarks_rules()
    {
        Assert.Equal(LocalActionState.SavedOnDevice, LeaveFormLogic.StateOf(false, 0, false));
        Assert.Equal(LocalActionState.PendingUpload, LeaveFormLogic.StateOf(false, 2, false));
        Assert.Equal(LocalActionState.UploadError, LeaveFormLogic.StateOf(false, 1, true));
        Assert.Equal(LocalActionState.ServerConfirmed, LeaveFormLogic.StateOf(true, 1, false));
        Assert.True(LeaveFormLogic.RemarksRequired(LeaveDecision.Reject));
        Assert.True(LeaveFormLogic.RemarksRequired(LeaveDecision.Clarify));
        Assert.False(LeaveFormLogic.RemarksRequired(LeaveDecision.Approve));
        Assert.True(LeaveFormLogic.AttachmentTypeAllowed("application/pdf"));
        Assert.False(LeaveFormLogic.AttachmentTypeAllowed("image/png"));
    }

    [Fact]
    public void Enterprise_outbox_operations_use_local_only_owner_types()
    {
        Assert.True(EnterpriseOperations.Is(EnterpriseOperations.LeaveDecision));
        Assert.False(EnterpriseOperations.Is("FuelSubmit"));
        Assert.False(Enum.IsDefined(EnterpriseOperations.LeaveOwner));
        Assert.False(Enum.IsDefined(EnterpriseOperations.BroadcastOwner));
    }
}
