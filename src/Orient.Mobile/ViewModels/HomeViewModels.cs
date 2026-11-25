using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Orient.Contracts.Auth;
using Orient.Domain;
using Orient.Mobile.Core;
using Orient.Mobile.Services;
using Orient.Mobile.Services.Business;
using Orient.Mobile.Services.Enterprise;
using Orient.Mobile.Services.Sync;

namespace Orient.Mobile.ViewModels;

public sealed partial class HomeTile : ObservableObject
{
    public HomeTile(string key, string route) { Key = key; Route = route; }
    public string Key { get; }
    public string Route { get; }
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _icon = "";
    [ObservableProperty] private int _badge;
    public bool HasBadge => Badge > 0;
    partial void OnBadgeChanged(int value) => OnPropertyChanged(nameof(HasBadge));

    /// <summary>Soft tint for the icon circle, one per service family, so the grid is scannable at a glance.</summary>
    public Microsoft.Maui.Graphics.Color IconBg => TintFor(Key);

    public static Microsoft.Maui.Graphics.Color TintFor(string key) => Microsoft.Maui.Graphics.Color.FromArgb(key switch
    {
        MenuKeys.Fuel or MenuKeys.FuelHistory => "#FCEBEA",
        MenuKeys.Attendance or MenuKeys.MyAttendance or MenuKeys.MyRoute => "#E8EEFB",
        MenuKeys.Visits or MenuKeys.NewVisit or MenuKeys.TeamTracking => "#E6F4EF",
        MenuKeys.LeaveApply or MenuKeys.LeaveMine or MenuKeys.LeaveApprovals => "#FBF0E0",
        MenuKeys.SalarySlips => "#F1ECFB",
        MenuKeys.Inbox or MenuKeys.BroadcastCreate or MenuKeys.BroadcastReports => "#E2F3F1",
        _ => "#EBEEF4"
    });

    /// <summary>Menu key → bundled icon (the server's icon hint is only a name; unknown keys get a neutral icon).</summary>
    public static string IconFor(string key) => key switch
    {
        MenuKeys.Attendance => "ic_attendance.png",
        MenuKeys.MyAttendance => "ic_calendar.png",
        MenuKeys.MyRoute => "ic_route.png",
        MenuKeys.NewVisit => "ic_visit_new.png",
        MenuKeys.Visits => "ic_visits.png",
        MenuKeys.Fuel => "ic_fuel.png",
        MenuKeys.FuelHistory => "ic_fuel_history.png",
        MenuKeys.LeaveApply => "ic_leave.png",
        MenuKeys.LeaveMine => "ic_leave_mine.png",
        MenuKeys.LeaveApprovals => "ic_approvals.png",
        MenuKeys.SalarySlips => "ic_salary.png",
        MenuKeys.Inbox => "ic_inbox.png",
        MenuKeys.BroadcastCreate => "ic_broadcast.png",
        MenuKeys.BroadcastReports => "ic_report.png",
        MenuKeys.TeamTracking => "ic_team.png",
        MenuKeys.PendingUploads => "ic_upload.png",
        MenuKeys.Settings => "ic_settings.png",
        _ => "ic_bell.png"
    };
}

public sealed partial class HomeViewModel : BaseViewModel
{
    private readonly AppState _state;
    private readonly SessionService _session;
    private readonly SyncEngine _sync;
    private readonly DataRefreshService _refresh;
    private readonly AppUpdateService _update;
    private readonly ITrackingController _tracking;
    private readonly ILocationService _location;
    private readonly SettingsService _settingsService;
    private readonly AccessService _access;
    private readonly BroadcastService _broadcasts;
    private readonly LeaveService _leave;
    private IDispatcherTimer? _timer;
    private string _tileSignature = "";

    public HomeViewModel(AppState state, SessionService session, SyncEngine sync, DataRefreshService refresh,
        AppUpdateService update, ITrackingController tracking, ILocationService location, SettingsService settingsService,
        AccessService access, BroadcastService broadcasts, LeaveService leave)
    {
        _settingsService = settingsService;
        _state = state;
        _session = session;
        _sync = sync;
        _refresh = refresh;
        _update = update;
        _tracking = tracking;
        _location = location;
        _access = access;
        _broadcasts = broadcasts;
        _leave = leave;
        _state.PropertyChanged += OnStateChanged;
        LocalizationManager.Instance.LanguageChanged += (_, _) => MainThread.BeginInvokeOnMainThread(() => { _tileSignature = ""; RaiseAll(); _ = RefreshStatusAsync(); });
        _access.Changed += (_, _) => MainThread.BeginInvokeOnMainThread(() => _ = RefreshStatusAsync());
        _broadcasts.InboxChanged += (_, _) => MainThread.BeginInvokeOnMainThread(() => _ = RefreshStatusAsync());
    }

    public AppState State => _state;
    public BrandingInfo Branding { get; } = new();
    /// <summary>Dynamic menu (design §1.5): built from the permission snapshot; Pending Uploads and Settings always present.</summary>
    public ObservableCollection<HomeTile> Tiles { get; } = new();

    [ObservableProperty] private string _welcomeText = "";
    [ObservableProperty] private string _employeeCodeText = "";
    [ObservableProperty] private bool _showFirstRunTips;

    private const string FirstRunTipsKey = "home_tips_seen";

    /// <summary>Greeting key by local time of day (morning / afternoon / evening).</summary>
    private static string GreetingKey()
    {
        var h = DateTime.Now.Hour;
        return h < 12 ? "Home_GreetMorning" : h < 17 ? "Home_GreetAfternoon" : "Home_GreetEvening";
    }

    [RelayCommand]
    private void DismissTips()
    {
        ShowFirstRunTips = false;
        Preferences.Default.Set(FirstRunTipsKey, true);
    }
    [ObservableProperty] private bool _onlineSessionExpired;
    [ObservableProperty] private int _unreadNotifications;
    [ObservableProperty] private string? _receiptReminderText;
    [ObservableProperty] private string? _accessBannerText;
    [ObservableProperty] private string? _emergencyText;
    private Guid? _emergencyId;

    public string DutyText => _state.DutyActive && _state.DutyStartUtc.HasValue
        ? LocalizationManager.F("Home_OnDuty", Local(_state.DutyStartUtc.Value, "HH:mm")) : LocalizationManager.T("Home_OffDuty");
    public string TrackingText => !_state.DutyActive ? LocalizationManager.T("Home_TrackingStopped")
        : !_state.TrackingRunning ? LocalizationManager.T("Duty_TrackingNotRunning")
        : _state.LastFixUtc.HasValue ? LocalizationManager.F("Home_TrackingActive", Local(_state.LastFixUtc.Value, "HH:mm"))
        : LocalizationManager.T("Home_TrackingWaiting");
    public bool TrackingOk => !_state.DutyActive || _state.TrackingRunning;
    public string GpsText => _state.GpsEnabled ? LocalizationManager.T("Home_GpsOn") : LocalizationManager.T("Home_GpsOff");
    public string InternetText => _state.IsOnline ? LocalizationManager.T("Home_Online") : LocalizationManager.T("Home_Offline");
    public string LastSyncText => _state.IsSyncing ? LocalizationManager.T("Home_Syncing")
        : _state.LastSuccessfulSyncUtc.HasValue ? Local(_state.LastSuccessfulSyncUtc.Value) : LocalizationManager.T("Common_Never");
    public string PendingText => $"{_state.PendingTransactions} + GPS {_state.PendingGpsPoints}";
    public string DutyButtonText => _state.DutyActive ? LocalizationManager.T("Home_EndDuty") : LocalizationManager.T("Home_StartDuty");
    public string DutyIcon => _state.DutyActive ? "ic_duty_stop.png" : "ic_duty_start.png";

    private void OnStateChanged(object? sender, PropertyChangedEventArgs e) => MainThread.BeginInvokeOnMainThread(RaiseAll);

    private void RaiseAll()
    {
        foreach (var p in new[] { nameof(DutyText), nameof(TrackingText), nameof(TrackingOk), nameof(GpsText), nameof(InternetText),
                     nameof(LastSyncText), nameof(PendingText), nameof(DutyButtonText), nameof(DutyIcon) })
            OnPropertyChanged(p);
        foreach (var t in Tiles)
        {
            if (t.Key == MenuKeys.Duty) { t.Title = DutyButtonText; t.Icon = DutyIcon; }
            if (t.Key == MenuKeys.PendingUploads) t.Badge = _state.PendingTotal;
        }
    }

    public override async Task OnAppearingAsync()
    {
        await _session.ReloadAsync();
        await _access.EnsureLoadedAsync();
        var p = _session.Profile;
        var hi = LocalizationManager.Instance.CurrentLanguage == "hi";
        var name = hi && !string.IsNullOrWhiteSpace(p?.FullNameHindi) ? p!.FullNameHindi! : p?.FullName ?? _session.Session?.EmployeeCode ?? "";
        WelcomeText = LocalizationManager.F(GreetingKey(), name);
        EmployeeCodeText = LocalizationManager.F("Home_EmployeeCode", _session.Session?.EmployeeCode ?? "");
        OnlineSessionExpired = _session.OnlineSessionExpired;
        ShowFirstRunTips = !Preferences.Default.Get(FirstRunTipsKey, false);
        await Branding.LoadAsync(_refresh);
        await RefreshStatusAsync();
        _timer ??= Microsoft.Maui.Controls.Application.Current!.Dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(30);
        _timer.Tick -= OnTick;
        _timer.Tick += OnTick;
        _timer.Start();
        if (NotificationRouting.Take() is string route) await AppFlow.PushAsync(route);
    }

    public override void OnDisappearing() => _timer?.Stop();

    private async void OnTick(object? sender, EventArgs e) => await RefreshStatusAsync();

    private async Task RefreshStatusAsync()
    {
        _state.TrackingRunning = _tracking.IsRunning;
        _state.GpsEnabled = _location.IsLocationEnabled();
        await _state.RefreshAsync();
        try
        {
            var conn = await IPlatformApplication.Current!.Services.GetRequiredService<Data.LocalDatabase>().GetAsync();
            UnreadNotifications = await conn.Table<Models.Local.LocalNotification>().Where(n => !n.IsRead).CountAsync();
            var hours = _settingsService.Current.GetInt(SettingKeys.AllowDelayedReceiptHours, 0, 720);
            var deferred = await conn.Table<Models.Local.LocalFuel>().Where(f => f.ReceiptDeferred && f.ReceiptAttachedUtc == null).ToListAsync();
            ReceiptReminderText = ReceiptReminder.Text(deferred.Select(f => ReceiptReminder.DueUtc(f, hours)).ToList(), hours);
        }
        catch (Exception) { }
        await BuildTilesAsync();
        RaiseAll();
    }

    private async Task BuildTilesAsync()
    {
        var entries = _access.BuildMenu().ToList();
        // An active duty can always be ended, even if duty permissions were withdrawn meanwhile.
        if (_state.DutyActive && entries.All(e => e.Key != MenuKeys.Duty) && MenuMap.Find(MenuKeys.Duty) is { } duty)
            entries.Insert(0, new Orient.Mobile.Core.Enterprise.HomeMenuEntry(duty.Key, DutyButtonText, duty.Icon, duty.Route, duty.Order, null));
        var signature = string.Join("|", entries.Select(e => e.Key + ":" + e.Title));
        if (signature != _tileSignature)
        {
            _tileSignature = signature;
            Tiles.Clear();
            foreach (var e in entries)
                Tiles.Add(new HomeTile(e.Key, e.Route) { Title = e.Title, Icon = HomeTile.IconFor(e.Key), Badge = e.Badge ?? 0 });
        }
        AccessBannerText = _access.IsExpired ? LocalizationManager.T("Access_ExpiredBanner")
            : !_access.HasSnapshot ? LocalizationManager.T("Access_NotLoadedBanner") : null;
        try
        {
            var unread = await _broadcasts.UnreadCountAsync();
            var approvals = 0;
            if (Tiles.Any(t => t.Key == MenuKeys.LeaveApprovals))
            {
                var intents = await _leave.DecisionIntentsAsync();
                approvals = (await _leave.GetApprovalsAsync()).Count(a => !intents.ContainsKey(a.LeaveRequestId));
            }
            var serverBadges = entries.ToDictionary(e => e.Key, e => e.Badge ?? 0);
            foreach (var t in Tiles)
            {
                t.Badge = t.Key switch
                {
                    MenuKeys.Inbox => unread,
                    MenuKeys.LeaveApprovals => approvals > 0 ? approvals : serverBadges.GetValueOrDefault(t.Key),
                    MenuKeys.PendingUploads => _state.PendingTotal,
                    _ => serverBadges.GetValueOrDefault(t.Key)
                };
            }
            var attention = Tiles.Any(t => t.Key == MenuKeys.Inbox) ? await _broadcasts.AttentionNeededAsync() : null;
            _emergencyId = attention?.BroadcastId;
            EmergencyText = attention == null ? null : LocalizationManager.F("Home_EmergencyMessage", attention.Title);
        }
        catch (Exception) { }
    }

    private async Task<bool> GuardUpdateAsync()
    {
        if (!_state.MandatoryUpdatePending) return true;
        await Dialogs.AlertAsync(LocalizationManager.T("Home_UpdateRequired"));
        return false;
    }

    /// <summary>Actions that capture or depend on the device location; blocked when location services are off.</summary>
    private static bool RequiresLocation(string key) =>
        key is MenuKeys.Attendance or MenuKeys.Fuel or MenuKeys.NewVisit or MenuKeys.MyRoute;

    [RelayCommand]
    private async Task OpenTileAsync(HomeTile? tile)
    {
        if (tile == null) return;
        // Pending uploads and settings always stay available, even when a mandatory update blocks everything else.
        if (tile.Key is not (MenuKeys.PendingUploads or MenuKeys.Settings) && !await GuardUpdateAsync()) return;
        if (RequiresLocation(tile.Key) && !_location.IsLocationEnabled())
        {
            _state.GpsEnabled = false;
            await Dialogs.AlertAsync(LocalizationManager.T("Location_RequiredToContinue"));
            return;
        }
        await AppFlow.PushAsync(tile.Route);
    }

    [RelayCommand] private Task PendingAsync() => AppFlow.PushAsync(Routes.Pending);
    [RelayCommand] private async Task NotificationsAsync() { if (await GuardUpdateAsync()) await AppFlow.PushAsync(Routes.Notifications); }
    [RelayCommand] private Task SettingsAsync() => AppFlow.PushAsync(Routes.Settings);
    [RelayCommand] private Task OpenFuelHistoryAsync() => AppFlow.PushAsync(Routes.FuelHistory);

    [RelayCommand]
    private Task OpenEmergencyAsync() => _emergencyId is Guid id
        ? AppFlow.PushAsync(Routes.Inbox, new Dictionary<string, object> { ["open"] = id.ToString() })
        : AppFlow.PushAsync(Routes.Inbox);

    [RelayCommand]
    private async Task RefreshAccessAsync()
    {
        IsBusy = true;
        try
        {
            if (!await _access.RefreshAsync(CancellationToken.None)) await Dialogs.ToastAsync(LocalizationManager.T("Err_Network"));
        }
        finally { IsBusy = false; }
        await RefreshStatusAsync();
    }

    [RelayCommand]
    private async Task SyncNowAsync()
    {
        var r = await _sync.RunAsync("manual", force: true, CancellationToken.None);
        if (r.Ran && r.Success) _ = _refresh.RefreshAllAsync(CancellationToken.None);
        await Dialogs.ToastAsync(!r.Ran ? LocalizationManager.F("Pending_SyncSkipped", r.SkippedReason) : r.Success
            ? LocalizationManager.T("Pending_SyncDone") : LocalizationManager.F("Pending_SyncFailed", r.Error));
    }

    [RelayCommand]
    private Task UpdateNowAsync() => UpdateUi.PromptAndInstallAsync(_update, this);

    [RelayCommand]
    private Task SignInAgainAsync() => AppFlow.GoAsync(Routes.Login);
}

// <summary>Shared update dialog + download flow (Home banner and Settings).</summary>
public static class UpdateUi
{
    public static async Task PromptAndInstallAsync(AppUpdateService update, BaseViewModel vm, bool userInitiated = false)
    {
        var latest = update.Latest ?? await update.CheckAsync(CancellationToken.None);
        var release = latest?.Release;
        if (latest is not { UpdateAvailable: true } || release == null || release.VersionCode <= AppUpdateService.CurrentVersionCode)
        {
            if (userInitiated) await Dialogs.AlertAsync(LocalizationManager.T("Settings_UpToDate"));
            return;
        }
        var notes = LocalizationManager.Instance.CurrentLanguage == "hi" && !string.IsNullOrWhiteSpace(release.ReleaseNotesHindi)
            ? release.ReleaseNotesHindi : release.ReleaseNotes;
        var message = LocalizationManager.F("Update_Available", release.VersionName)
                      + (latest.UpdateRequired ? "\n" + LocalizationManager.T("Update_Mandatory") : "")
                      + (string.IsNullOrWhiteSpace(notes) ? "" : "\n\n" + notes);
        var go = await Dialogs.ConfirmAsync(message, LocalizationManager.T("Update_Title"), LocalizationManager.T("Update_Download"),
            LocalizationManager.T("Update_Later"));
        if (!go) return;
        if (!update.CanInstall)
        {
            await Dialogs.AlertAsync(LocalizationManager.T("Update_AllowInstall"));
            update.OpenInstallPermission();
            return;
        }
        vm.IsBusy = true;
        try
        {
            var progress = new Progress<double>(p => vm.InfoMessage = LocalizationManager.F("Update_Downloading", p));
            await update.DownloadAndInstallAsync(release, progress, CancellationToken.None);
            vm.InfoMessage = null;
        }
        catch (Exception ex)
        {
            vm.InfoMessage = null;
            await Dialogs.AlertAsync(LocalizationManager.F("Update_Failed", ex.Message));
        }
        finally
        {
            vm.IsBusy = false;
        }
    }
}

public sealed partial class AttendanceViewModel : BaseViewModel
{
    public override string? MenuKey => MenuKeys.Attendance;

    private readonly SessionService _session;
    private readonly SettingsService _settings;
    private readonly AttendanceService _attendance;
    private readonly CaptureService _capture;
    private readonly VoiceGuidanceService _voice;
    private readonly IPlatformPermissions _permissions;

    public AttendanceViewModel(SessionService session, SettingsService settings, AttendanceService attendance, CaptureService capture,
        VoiceGuidanceService voice, IPlatformPermissions permissions, FieldContextService field)
    {
        _session = session;
        _settings = settings;
        _attendance = attendance;
        _capture = capture;
        _voice = voice;
        _permissions = permissions;
        Location = new LocationPanel(field);
    }

    public LocationPanel Location { get; }
    public ObservableCollection<Option<AttendanceCategory>> Categories { get; } = new();
    public ObservableCollection<Option<AttendanceType>> Types { get; } = new();
    public ObservableCollection<ReportingLocationDto> ReportingLocations { get; } = new();

    [ObservableProperty] private Option<AttendanceCategory>? _selectedCategory;
    [ObservableProperty] private Option<AttendanceType>? _selectedType;
    [ObservableProperty] private ReportingLocationDto? _selectedLocation;
    [ObservableProperty] private string? _geofenceText;
    [ObservableProperty] private bool _insideGeofence;
    [ObservableProperty] private CaptureResult? _selfie;
    [ObservableProperty] private string? _remarks;
    [ObservableProperty] private bool _selfieRequired;
    [ObservableProperty] private bool _hasCategories = true;

    public byte[]? SelfiePreview => Selfie?.Jpeg;
    partial void OnSelfieChanged(CaptureResult? value) => OnPropertyChanged(nameof(SelfiePreview));
    partial void OnSelectedLocationChanged(ReportingLocationDto? value) => UpdateGeofence();

    public override async Task OnAppearingAsync()
    {
        if (Categories.Count > 0) return; // keep state when returning from the camera
        var settings = await _settings.GetAsync();
        SelfieRequired = settings.GetBool(SettingKeys.RequireAttendanceSelfie);
        var profile = _session.Profile;
        foreach (var c in profile?.AllowedAttendanceCategories ?? Array.Empty<AttendanceCategory>())
            Categories.Add(new Option<AttendanceCategory>(c, LocalizationManager.T("AttCat_" + c)));
        HasCategories = Categories.Count > 0;
        SelectedCategory = Categories.FirstOrDefault();
        Types.Add(new Option<AttendanceType>(AttendanceType.CheckIn, LocalizationManager.T("Att_TypeIn")));
        Types.Add(new Option<AttendanceType>(AttendanceType.CheckOut, LocalizationManager.T("Att_TypeOut")));
        SelectedType = Types[0];
        foreach (var l in profile?.ReportingLocations ?? Array.Empty<ReportingLocationDto>()) ReportingLocations.Add(l);
        SelectedLocation = ReportingLocations.FirstOrDefault(l => l.IsPrimary) ?? ReportingLocations.FirstOrDefault();
        _ = _voice.SpeakKeyAsync("Voice_Attendance");
        _ = IPlatformApplication.Current!.Services.GetRequiredService<SecurityEventService>().AuditAsync("Attendance", "Initiated");
        await RefreshLocationAsync();
    }

    [RelayCommand]
    private async Task RefreshLocationAsync()
    {
        if (!await _permissions.RequestForegroundLocationAsync())
        {
            Location.WarningText = LocalizationManager.T("Perm_LocationDenied");
            return;
        }
        var ctx = await Location.AcquireAsync();
        if (ctx?.Fix is { } fix && ReportingLocations.Count > 0)
        {
            var nearest = LocationMath.Nearest(fix.Latitude, fix.Longitude, ReportingLocations, _settings.Current.GetInt(SettingKeys.GeofenceRadiusMeters, 10, 100_000));
            if (nearest != null) SelectedLocation = nearest.Location; // auto-pick nearest; employee may change
        }
        UpdateGeofence();
    }

    private void UpdateGeofence()
    {
        var fix = Location.Context?.Fix;
        if (fix == null || SelectedLocation == null) { GeofenceText = null; return; }
        var radius = SelectedLocation.RadiusMeters > 0 ? SelectedLocation.RadiusMeters : _settings.Current.GetInt(SettingKeys.GeofenceRadiusMeters, 10, 100_000);
        var d = GeoMath.DistanceMeters(fix.Latitude, fix.Longitude, SelectedLocation.Latitude, SelectedLocation.Longitude);
        InsideGeofence = d <= radius;
        GeofenceText = LocalizationManager.F("Att_Distance", d, SelectedLocation.Name) + " • " +
                       LocalizationManager.T(InsideGeofence ? "Att_InsideGeofence" : "Att_OutsideGeofence");
    }

    [RelayCommand]
    private async Task TakeSelfieAsync()
    {
        var liveness = _settings.Current.GetBool(SettingKeys.EnableLivenessCheck);
        var r = await _capture.CaptureAsync(new CaptureRequest(CaptureMode.Selfie, EvidenceKind.AttendanceSelfie, "Att_Selfie", "Camera_LookAtCamera", liveness));
        if (r != null) Selfie = r;
    }

    [RelayCommand]
    private Task SaveAsync() => RunAsync(async () =>
    {
        if (SelectedCategory == null) { ErrorMessage = LocalizationManager.T("Att_NoCategories"); return; }
        if (SelfieRequired && Selfie == null) { ErrorMessage = LocalizationManager.T("Att_SelfieRequired"); return; }
        var ctx = await Location.EnsureFreshAsync(TimeSpan.FromMinutes(2));
        if (ctx == null) return;
        if (ctx.Blocked) { await Dialogs.AlertAsync(ctx.BlockMessage!); return; }
        await _attendance.SubmitAsync(SelectedType?.Value ?? AttendanceType.CheckIn, SelectedCategory.Value, SelectedLocation, ctx, Selfie, Remarks);
        _ = _voice.SpeakKeyAsync("Voice_Saved");
        await Dialogs.AlertAsync(LocalizationManager.T("Att_Saved"));
        await Shell.Current.GoToAsync("..");
    }, showAlert: true);
}

public sealed partial class DutyViewModel : BaseViewModel
{
    public override string? MenuKey => MenuKeys.Duty;

    private readonly DutyService _duty;
    private readonly SettingsService _settings;
    private readonly AppState _state;
    private readonly ITrackingController _tracking;
    private readonly IPlatformPermissions _permissions;
    private readonly CaptureService _capture;

    public DutyViewModel(DutyService duty, SettingsService settings, AppState state, ITrackingController tracking,
        IPlatformPermissions permissions, FieldContextService field, CaptureService capture)
    {
        _capture = capture;
        _duty = duty;
        _settings = settings;
        _state = state;
        _tracking = tracking;
        _permissions = permissions;
        Location = new LocationPanel(field);
    }

    public LocationPanel Location { get; }

    [ObservableProperty] private bool _dutyActive;
    [ObservableProperty] private string? _sinceText;
    [ObservableProperty] private string? _windowText;
    [ObservableProperty] private string? _intervalText;
    [ObservableProperty] private string? _lastFixText;
    [ObservableProperty] private bool _trackingRunning;
    [ObservableProperty] private bool _backgroundMissing;

    public override async Task OnAppearingAsync()
    {
        var s = await _settings.GetAsync();
        WindowText = LocalizationManager.F("Duty_Window", s.GetString(SettingKeys.TrackingDutyStartLocal), s.GetString(SettingKeys.TrackingDutyEndLocal));
        IntervalText = LocalizationManager.F("Duty_Interval", FormatInterval(s.GpsIntervalSeconds));
        await RefreshAsync();
        _ = Location.AcquireAsync();
    }

    private async Task RefreshAsync()
    {
        var active = await _duty.GetActiveAsync();
        DutyActive = active != null;
        SinceText = active != null ? LocalizationManager.F("Duty_Since", Local(active.StartUtc, "dd MMM HH:mm")) : null;
        LastFixText = active?.LastFixUtc is DateTime f ? LocalizationManager.F("Duty_LastFix", Local(f, "HH:mm:ss")) : null;
        TrackingRunning = _tracking.IsRunning;
        BackgroundMissing = !_permissions.Get().BackgroundLocation;
        await _state.RefreshAsync();
    }

    public static string FormatInterval(int seconds) => seconds % 60 == 0
        ? LocalizationManager.F("Duty_Minutes", seconds / 60) : LocalizationManager.F("Duty_Seconds", seconds);

    [RelayCommand]
    private Task StartAsync() => RunAsync(async () =>
    {
        if (!await _permissions.RequestForegroundLocationAsync()) { ErrorMessage = LocalizationManager.T("Perm_LocationDenied"); return; }
        await _permissions.RequestNotificationsAsync();
        if (!await Dialogs.ConfirmAsync(LocalizationManager.F("Duty_ConfirmStart", FormatInterval(_settings.Current.GpsIntervalSeconds)))) return;
        var ctx = await Location.EnsureFreshAsync(TimeSpan.FromMinutes(2));
        if (ctx == null) return;
        if (ctx.Blocked) { await Dialogs.AlertAsync(ctx.BlockMessage!); return; }
        CaptureResult? selfie = null;
        if (_settings.Current.GetBool(SettingKeys.RequireDutyStartSelfie))
        {
            // Same in-app front camera and face checks as the attendance selfie.
            selfie = await _capture.CaptureAsync(new CaptureRequest(CaptureMode.Selfie, EvidenceKind.DutyStartSelfie, "Duty_SelfieTitle",
                "Camera_LookAtCamera", _settings.Current.GetBool(SettingKeys.EnableLivenessCheck)));
            if (selfie == null) { ErrorMessage = LocalizationManager.T("Duty_SelfieRequired"); return; }
        }
        var r = await _duty.StartAsync(ctx, selfie);
        if (!r.Ok) { ErrorMessage = r.Message; return; }
        await Dialogs.AlertAsync(LocalizationManager.T("Duty_Started") + (r.Message != null ? "\n\n" + r.Message : ""));
        await RefreshAsync();
    }, showAlert: true);

    [RelayCommand]
    private Task EndAsync() => RunAsync(async () =>
    {
        if (!await Dialogs.ConfirmAsync(LocalizationManager.T("Duty_ConfirmEnd"))) return;
        var ctx = await Location.EnsureFreshAsync(TimeSpan.FromMinutes(2));
        // Ending duty is never blocked by mock-location policy (stopping tracking must always be possible); the
        // mock flag still travels with the fix.
        var r = await _duty.EndAsync(DutyService.EndReasonEmployee, ctx);
        if (!r.Ok) { ErrorMessage = r.Message; return; }
        await Dialogs.AlertAsync(LocalizationManager.T("Duty_Ended"));
        await RefreshAsync();
    }, showAlert: true);

    [RelayCommand]
    private async Task FixBackgroundAsync()
    {
        await _permissions.RequestBackgroundLocationAsync();
        BackgroundMissing = !_permissions.Get().BackgroundLocation;
        if (BackgroundMissing) _permissions.OpenAppSettings();
    }
}
