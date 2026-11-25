using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Orient.Domain;
using Orient.Mobile.Core;
using Orient.Mobile.Data;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services;
using Orient.Mobile.Services.Business;
using Orient.Mobile.Services.Sync;

namespace Orient.Mobile.ViewModels;

/// <summary>Reminder text for deferred fuel receipts (AllowDelayedReceiptHours).</summary>
public static class ReceiptReminder
{
    /// <summary>Server deadline when known (FuelTransactionDto.ReceiptDueUtc), else capture time + AllowDelayedReceiptHours.</summary>
    public static DateTime DueUtc(LocalFuel f, int deferHours) => f.ReceiptDueUtc is DateTime due
        ? DateTime.SpecifyKind(due, DateTimeKind.Utc)
        : DateTime.SpecifyKind(f.DeviceCaptureTimeUtc, DateTimeKind.Utc).AddHours(deferHours);

    /// <summary>
    /// windowHours = 0: always show when something is pending. Otherwise shown only when the next receipt is overdue or
    /// due within 25 % of the allowed window (at least 6 h).
    /// </summary>
    public static string? Text(IReadOnlyList<DateTime> dueUtc, int windowHours = 0)
    {
        if (dueUtc.Count == 0) return null;
        var next = dueUtc.Min();
        var threshold = TimeSpan.FromHours(Math.Max(6, windowHours / 4.0));
        if (windowHours > 0 && next - DateTime.UtcNow > threshold) return null;
        return LocalizationManager.F("Fuel_ReceiptReminder", dueUtc.Count,
            next.ToLocalTime().ToString("dd MMM HH:mm", LocalizationManager.Instance.Culture));
    }
}

public sealed record FuelRow(LocalFuel Fuel, int DeferHours)
{
    public DateTime ReceiptDueUtc => ReceiptReminder.DueUtc(Fuel, DeferHours);
    /// <summary>Deferred receipt not yet attached on this device.</summary>
    public bool CanAttachReceipt => Fuel.ReceiptDeferred && Fuel.ReceiptAttachedUtc == null;
    public bool ReceiptOverdue => CanAttachReceipt && DateTime.UtcNow > ReceiptDueUtc;
    public string? ReceiptText => Fuel.ReceiptAttachedUtc is DateTime at
        ? LocalizationManager.F("Fuel_ReceiptAttachedOn", DateTime.SpecifyKind(at, DateTimeKind.Utc).ToLocalTime().ToString("dd MMM HH:mm", LocalizationManager.Instance.Culture))
        : !CanAttachReceipt ? null
        : LocalizationManager.F(ReceiptOverdue ? "Fuel_ReceiptOverdue" : "Fuel_ReceiptDue", ReceiptDueUtc.ToLocalTime().ToString("dd MMM HH:mm", LocalizationManager.Instance.Culture));

    public string Title => $"{Fuel.VehicleNumber} • {LocalizationManager.T("FuelType_" + Fuel.FuelType)}";
    public string Detail => $"{Fuel.Quantity:0.###} {FuelMath.UnitFor(Fuel.FuelType)} × ₹{Fuel.Rate:0.00} = ₹{Fuel.Amount:0.00} • {Fuel.OdometerKm} km";
    public string When => DateTime.SpecifyKind(Fuel.DeviceCaptureTimeUtc, DateTimeKind.Utc).ToLocalTime().ToString("dd MMM yyyy HH:mm", LocalizationManager.Instance.Culture);
    public SyncStatus Status => Fuel.SyncStatus;
    public string? Extra => string.Join(" • ", new[] {
        Fuel.Risk is RiskLevel r && r != RiskLevel.None ? LocalizationManager.T("Risk_" + r) : null, Fuel.FlagsText }.Where(s => !string.IsNullOrWhiteSpace(s)));
}

public sealed partial class FuelHistoryViewModel : BaseViewModel
{
    public override string? MenuKey => MenuKeys.FuelHistory;

    private readonly LocalDatabase _db;
    private readonly DataRefreshService _refresh;
    private readonly SettingsService _settings;
    private readonly CaptureService _capture;
    private readonly IOcrService _ocr;
    private readonly FuelService _fuel;

    public FuelHistoryViewModel(LocalDatabase db, DataRefreshService refresh, SettingsService settings, CaptureService capture,
        IOcrService ocr, FuelService fuel)
    {
        _db = db;
        _refresh = refresh;
        _settings = settings;
        _capture = capture;
        _ocr = ocr;
        _fuel = fuel;
    }

    public ObservableCollection<FuelRow> Items { get; } = new();
    [ObservableProperty] private bool _isRefreshing;
    [ObservableProperty] private string? _reminderText;

    public override Task OnAppearingAsync() => LoadAsync();

    private async Task LoadAsync()
    {
        var hours = (await _settings.GetAsync()).GetInt(SettingKeys.AllowDelayedReceiptHours, 0, 720);
        var conn = await _db.GetAsync();
        var rows = await conn.Table<LocalFuel>().OrderByDescending(f => f.DeviceCaptureTimeUtc).Take(200).ToListAsync();
        Items.Clear();
        foreach (var r in rows) Items.Add(new FuelRow(r, hours));
        // On the history screen the reminder is shown for every receipt still to attach.
        ReminderText = ReceiptReminder.Text(Items.Where(i => i.CanAttachReceipt).Select(i => i.ReceiptDueUtc).ToList());
    }

    /// <summary>Deferred receipt: in-app camera + receipt OCR (as wizard step 4), editable values with correction reason.</summary>
    [RelayCommand]
    private Task AttachReceiptAsync(FuelRow? row) => RunAsync(async () =>
    {
        if (row is not { CanAttachReceipt: true }) return;
        var photo = await _capture.CaptureAsync(new CaptureRequest(CaptureMode.Document, EvidenceKind.FuelReceiptPhoto, "Fuel_CaptureReceipt"));
        if (photo == null) return;
        var s = await _settings.GetAsync();
        var ocrOn = s.GetBool(SettingKeys.EnableDeviceOCR) && _ocr.IsAvailable;
        IReadOnlyList<Core.Ocr.OcrLine> lines = ocrOn ? await _ocr.RecognizeAsync(photo.Jpeg, CancellationToken.None) : Array.Empty<Core.Ocr.OcrLine>();
        if (!ocrOn) await Dialogs.AlertAsync(LocalizationManager.T("Fuel_OcrUnavailable"));
        var reading = Core.Ocr.ReceiptParser.Parse(lines, DateTime.Today);
        var detected = reading.BillNumber?.Value;

        var bill = await Dialogs.PromptAsync(string.IsNullOrEmpty(detected) ? LocalizationManager.T("Fuel_BillNumber")
            : LocalizationManager.F("Fuel_OcrRead", detected), LocalizationManager.T("Fuel_BillNumber"), initialValue: detected ?? "", maxLength: 40);
        if (bill == null) return;
        bill = bill.Trim();
        string? reason = null;
        var changed = !string.IsNullOrEmpty(detected) && !string.Equals(detected, bill, StringComparison.OrdinalIgnoreCase);
        if (changed && !s.GetBool(SettingKeys.EnableManualCorrection))
        {
            await Dialogs.AlertAsync(LocalizationManager.T("Fuel_ManualCorrectionDisabled"));
            bill = detected!;
        }
        else if (OcrValueBuilder.NeedsReason(detected, bill, null, s.GetBool(SettingKeys.RequireCorrectionReason)))
        {
            reason = await Dialogs.PromptAsync(LocalizationManager.T("Fuel_CorrectionReason"), LocalizationManager.T("Fuel_BillNumber"));
            if (string.IsNullOrWhiteSpace(reason)) { ErrorMessage = LocalizationManager.T("Fuel_ReasonRequired"); return; }
        }
        var station = await Dialogs.PromptAsync(LocalizationManager.T("Fuel_Station"), LocalizationManager.T("Fuel_Station"),
            initialValue: reading.StationName ?? row.Fuel.FuelStationName ?? "", maxLength: 200);
        if (station == null) return;
        var defaultDate = reading.BillDate ?? DateTime.SpecifyKind(row.Fuel.DeviceCaptureTimeUtc, DateTimeKind.Utc).ToLocalTime().Date;
        var dateText = await Dialogs.PromptAsync(LocalizationManager.T("Fuel_BillDatePrompt"), LocalizationManager.T("Fuel_BillDate"),
            initialValue: defaultDate.ToString("dd-MM-yyyy", System.Globalization.CultureInfo.InvariantCulture), maxLength: 10);
        if (dateText == null) return;
        var billDate = DateTime.TryParseExact(dateText.Trim(), new[] { "dd-MM-yyyy", "d-M-yyyy", "dd/MM/yyyy", "d/M/yyyy" },
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) ? d : defaultDate;

        var billValue = string.IsNullOrEmpty(bill) ? null
            : OcrValueBuilder.Build(reading.BillNumber?.DetectedText, detected, reading.BillNumber?.Confidence, bill, reason);
        await _fuel.AttachReceiptAsync(row.Fuel.FuelTransactionId, photo, billValue, station, billDate);
        await Dialogs.AlertAsync(LocalizationManager.T("Fuel_ReceiptAttachedSaved"));
        await LoadAsync();
    }, showAlert: true);

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try
        {
            if (Connectivity.Current.NetworkAccess == NetworkAccess.Internet) await _refresh.RefreshHistoryAsync(CancellationToken.None);
        }
        catch (Exception ex) { ErrorMessage = ex.Message; }
        finally
        {
            await LoadAsync();
            IsRefreshing = false;
        }
    }
}

public sealed record AttendanceRow(LocalAttendance A)
{
    public string Title => $"{LocalizationManager.T("AttType_" + A.AttendanceType)} • {LocalizationManager.T("AttCat_" + A.Category)}";
    public string When => DateTime.SpecifyKind(A.DeviceCaptureTimeUtc, DateTimeKind.Utc).ToLocalTime().ToString("ddd dd MMM yyyy HH:mm", LocalizationManager.Instance.Culture);
    public string Detail => string.Join(" • ", new[]
    {
        A.ReportingLocationName,
        A.DistanceFromLocationMeters is double d ? $"{d:0} m" : null,
        A.AccuracyMeters is double acc ? LocalizationManager.F("Gps_Accuracy", acc) : LocalizationManager.T("Track_GpsUnavailable")
    }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public SyncStatus Status => A.SyncStatus;
    public string? Flags => A.FlagsText;
}

public sealed partial class MyAttendanceViewModel : BaseViewModel
{
    public override string? MenuKey => MenuKeys.MyAttendance;

    private readonly LocalDatabase _db;
    private readonly DataRefreshService _refresh;

    public MyAttendanceViewModel(LocalDatabase db, DataRefreshService refresh)
    {
        _db = db;
        _refresh = refresh;
    }

    public ObservableCollection<AttendanceRow> Items { get; } = new();
    [ObservableProperty] private bool _isRefreshing;

    public override Task OnAppearingAsync() => LoadAsync();

    private async Task LoadAsync()
    {
        var conn = await _db.GetAsync();
        var rows = await conn.Table<LocalAttendance>().OrderByDescending(a => a.DeviceCaptureTimeUtc).Take(200).ToListAsync();
        Items.Clear();
        foreach (var r in rows) Items.Add(new AttendanceRow(r));
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try
        {
            if (Connectivity.Current.NetworkAccess == NetworkAccess.Internet) await _refresh.RefreshHistoryAsync(CancellationToken.None);
        }
        catch (Exception ex) { ErrorMessage = ex.Message; }
        finally
        {
            await LoadAsync();
            IsRefreshing = false;
        }
    }
}

public sealed record RoutePointRow(LocalGpsPoint P, bool GapBefore)
{
    public string Time => DateTime.SpecifyKind(P.DeviceCaptureTimeUtc, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm:ss");
    public string Title => P.EventType == TrackingEventType.Location ? LocalizationManager.T("Track_Location") : LocalizationManager.T("Track_" + P.EventType);
    public string Detail => P.Latitude is double lat && P.Longitude is double lon
        ? $"{lat:0.00000}, {lon:0.00000}" + (P.AccuracyMeters is double a ? "  " + LocalizationManager.F("Gps_Accuracy", a) : "") + (P.MockLocationSignal ? "  ⚠" : "")
        : "—";
    public string Battery => P.BatteryPercent is int b ? $"🔋 {b}%{(P.IsCharging == true ? " ⚡" : "")}" : "";
    public string Upload => P.Synced ? LocalizationManager.T("Hist_Uploaded") : LocalizationManager.T("Hist_NotUploaded");
    public bool IsDiagnostic => P.EventType != TrackingEventType.Location;
}

/// <summary>List of the day's recorded points (no map: a map is optional and nothing is drawn across GPS gaps).</summary>
public sealed partial class MyRouteViewModel : BaseViewModel
{
    public override string? MenuKey => MenuKeys.MyRoute;

    private readonly LocalDatabase _db;
    private readonly SettingsService _settings;

    public MyRouteViewModel(LocalDatabase db, SettingsService settings)
    {
        _db = db;
        _settings = settings;
    }

    public ObservableCollection<RoutePointRow> Points { get; } = new();
    [ObservableProperty] private DateTime _day = DateTime.Today;
    [ObservableProperty] private string? _summaryText;
    [ObservableProperty] private bool _isEmpty;

    public string DayText => Day.ToString("dddd, dd MMM yyyy", LocalizationManager.Instance.Culture);
    public bool CanGoNext => Day < DateTime.Today;
    partial void OnDayChanged(DateTime value)
    {
        OnPropertyChanged(nameof(DayText));
        OnPropertyChanged(nameof(CanGoNext));
    }

    public override Task OnAppearingAsync() => LoadAsync();

    private async Task LoadAsync()
    {
        var fromUtc = DateTime.SpecifyKind(Day.Date, DateTimeKind.Local).ToUniversalTime();
        var toUtc = fromUtc.AddDays(1);
        var conn = await _db.GetAsync();
        var rows = await conn.Table<LocalGpsPoint>()
            .Where(p => p.DeviceCaptureTimeUtc >= fromUtc && p.DeviceCaptureTimeUtc < toUtc)
            .OrderBy(p => p.DeviceCaptureTimeUtc).ToListAsync();
        var s = await _settings.GetAsync();
        var gap = TimeSpan.FromSeconds(s.GpsIntervalSeconds * Math.Max(2, s.GetInt(SettingKeys.GpsGapFactor, 2, 20)));
        Points.Clear();
        LocalGpsPoint? prevFix = null;
        double km = 0;
        var fixes = 0;
        foreach (var p in rows)
        {
            var isFix = p.EventType == TrackingEventType.Location && p.Latitude.HasValue && p.Longitude.HasValue;
            var gapBefore = isFix && prevFix != null && p.DeviceCaptureTimeUtc - prevFix.DeviceCaptureTimeUtc > gap;
            if (isFix)
            {
                fixes++;
                // Distance only within continuous segments; never across a gap.
                if (prevFix != null && !gapBefore)
                    km += GeoMath.DistanceMeters(prevFix.Latitude!.Value, prevFix.Longitude!.Value, p.Latitude!.Value, p.Longitude!.Value) / 1000.0;
                prevFix = p;
            }
            Points.Add(new RoutePointRow(p, gapBefore));
        }
        IsEmpty = rows.Count == 0;
        SummaryText = LocalizationManager.F("Hist_Points", fixes, km);
    }

    [RelayCommand]
    private Task PrevDayAsync()
    {
        Day = Day.AddDays(-1);
        return LoadAsync();
    }

    [RelayCommand]
    private Task NextDayAsync()
    {
        if (Day < DateTime.Today) Day = Day.AddDays(1);
        return LoadAsync();
    }
}

public sealed record PendingRow(OutboxItem Item)
{
    public string Title => Item.DisplayTitle ?? Item.Operation;
    public SyncStatus Status => Item.Status;
    public string Created => LocalizationManager.F("Pending_Created", DateTime.SpecifyKind(Item.CreatedUtc, DateTimeKind.Utc).ToLocalTime().ToString("dd MMM HH:mm", LocalizationManager.Instance.Culture));
    public string Attempts => LocalizationManager.F("Pending_Attempts", Item.Attempts);
    public string? NextAttempt => Item.Status is SyncStatus.UploadError or SyncStatus.PendingUpload && !Item.PermanentError && Item.NextAttemptUtc > DateTime.UtcNow && Item.NextAttemptUtc < DateTime.MaxValue.AddDays(-1)
        ? LocalizationManager.F("Pending_NextAttempt", DateTime.SpecifyKind(Item.NextAttemptUtc, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm")) : null;
    public string? LastError => string.IsNullOrWhiteSpace(Item.LastError) ? null : LocalizationManager.F("Pending_LastError", Item.LastError);
    public string? Remarks => string.IsNullOrWhiteSpace(Item.ServerRemarks) ? null : LocalizationManager.F("Pending_Remarks", Item.ServerRemarks);
    public bool NeedsAction => Item.PermanentError;
    public bool CanRetry => !OutboxStateMachine.IsServerConfirmed(Item.Status) && Item.Status != SyncStatus.Uploading;
}

/// <summary>A security / connectivity / audit event the server rejected — kept and shown with its reason.</summary>
public sealed record RejectedEventRow(LocalSecurityEvent E)
{
    public string Title => E.DisplayText;
    public string When => LocalizationManager.F("Pending_Created", DateTime.SpecifyKind(E.CreatedUtc, DateTimeKind.Utc).ToLocalTime().ToString("dd MMM HH:mm", LocalizationManager.Instance.Culture));
    public string Reason => LocalizationManager.F("Pending_LastError", string.Join(" ", new[] { E.RejectCode, E.RejectMessage }.Where(s => !string.IsNullOrWhiteSpace(s))));
}

public sealed partial class PendingUploadsViewModel : BaseViewModel
{
    private readonly LocalDatabase _db;
    private readonly SyncEngine _sync;
    private readonly AppState _state;
    private readonly Services.Enterprise.SecurityEventService _events;

    public PendingUploadsViewModel(LocalDatabase db, SyncEngine sync, AppState state, Services.Enterprise.SecurityEventService events)
    {
        _db = db;
        _sync = sync;
        _state = state;
        _events = events;
    }

    public ObservableCollection<RejectedEventRow> RejectedEvents { get; } = new();
    [ObservableProperty] private string? _eventsText;
    [ObservableProperty] private bool _hasRejectedEvents;

    private void OnSyncCompleted(object? sender, SyncSummary e) => MainThread.BeginInvokeOnMainThread(async () => await LoadAsync());

    public AppState State => _state;
    public ObservableCollection<PendingRow> Items { get; } = new();
    [ObservableProperty] private bool _showAll;
    [ObservableProperty] private bool _isRefreshing;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private string? _gpsText;
    [ObservableProperty] private string? _evidenceText;

    partial void OnShowAllChanged(bool value) => _ = LoadAsync();

    public override Task OnAppearingAsync()
    {
        _sync.Completed -= OnSyncCompleted;
        _sync.Completed += OnSyncCompleted;
        return LoadAsync();
    }

    public override void OnDisappearing() => _sync.Completed -= OnSyncCompleted;

    private async Task LoadAsync()
    {
        await _state.RefreshAsync();
        var conn = await _db.GetAsync();
        var rows = await conn.Table<OutboxItem>().OrderByDescending(o => o.CreatedUtc).Take(300).ToListAsync();
        Items.Clear();
        foreach (var r in rows.Where(r => ShowAll || !OutboxStateMachine.IsServerConfirmed(r.Status))) Items.Add(new PendingRow(r));
        IsEmpty = Items.Count == 0;
        GpsText = LocalizationManager.F("Pending_Gps", _state.PendingGpsPoints);
        EvidenceText = LocalizationManager.F("Pending_Evidence", _state.PendingEvidence);
        var rejected = await _events.RejectedAsync();
        EventsText = LocalizationManager.F("Pending_Events", await _events.PendingCountAsync(), rejected.Count);
        RejectedEvents.Clear();
        foreach (var e in rejected.Take(20)) RejectedEvents.Add(new RejectedEventRow(e));
        HasRejectedEvents = RejectedEvents.Count > 0;
    }

    [RelayCommand]
    private async Task RetryEventAsync(RejectedEventRow? row)
    {
        if (row == null) return;
        await _events.RetryAsync(row.E.EventId);
        _sync.Trigger("retry-event");
        await LoadAsync();
    }

    [RelayCommand]
    private async Task SyncNowAsync()
    {
        IsBusy = true;
        try
        {
            var r = await _sync.RunAsync("manual", force: true, CancellationToken.None);
            InfoMessage = !r.Ran ? LocalizationManager.F("Pending_SyncSkipped", r.SkippedReason)
                : r.Success ? LocalizationManager.T("Pending_SyncDone") : LocalizationManager.F("Pending_SyncFailed", r.Error);
        }
        finally
        {
            IsBusy = false;
            IsRefreshing = false;
            await LoadAsync();
        }
    }

    [RelayCommand]
    private async Task RetryAsync(PendingRow? row)
    {
        if (row == null) return;
        await _sync.RetryItemAsync(row.Item.Id);
        await LoadAsync();
    }
}

public sealed partial class NotificationsViewModel : BaseViewModel
{
    private readonly LocalDatabase _db;
    private readonly DataRefreshService _refresh;

    public NotificationsViewModel(LocalDatabase db, DataRefreshService refresh)
    {
        _db = db;
        _refresh = refresh;
    }

    public ObservableCollection<LocalNotification> Items { get; } = new();
    [ObservableProperty] private bool _isRefreshing;
    [ObservableProperty] private bool _isEmpty;

    public override async Task OnAppearingAsync()
    {
        await LoadAsync();
        if (Connectivity.Current.NetworkAccess == NetworkAccess.Internet) await RefreshAsync();
    }

    private async Task LoadAsync()
    {
        var conn = await _db.GetAsync();
        var rows = await conn.Table<LocalNotification>().OrderByDescending(n => n.CreatedUtc).Take(200).ToListAsync();
        Items.Clear();
        foreach (var r in rows) Items.Add(r);
        IsEmpty = Items.Count == 0;
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try { await _refresh.RefreshNotificationsAsync(CancellationToken.None); }
        catch (Exception ex) { ErrorMessage = ex.Message; }
        finally
        {
            await LoadAsync();
            IsRefreshing = false;
        }
    }

    [RelayCommand]
    private async Task OpenAsync(LocalNotification? n)
    {
        if (n == null) return;
        await Dialogs.AlertAsync(n.Body, n.Title);
        await _refresh.MarkNotificationReadAsync(n.NotificationId, CancellationToken.None);
        await LoadAsync();
    }
}

public sealed partial class SettingsViewModel : BaseViewModel
{
    private readonly SessionService _session;
    private readonly SettingsService _settings;
    private readonly ServerConfig _server;
    private readonly SecureKeyStore _keys;
    private readonly DataRefreshService _refresh;
    private readonly AppUpdateService _update;
    private readonly VoiceGuidanceService _voice;
    private readonly DutyService _duty;
    private readonly IPlatformPermissions _permissions;
    private readonly LocalDatabase _db;
    private readonly SyncEngine _sync;

    public SettingsViewModel(SessionService session, SettingsService settings, ServerConfig server, SecureKeyStore keys, DataRefreshService refresh,
        AppUpdateService update, VoiceGuidanceService voice, DutyService duty, IPlatformPermissions permissions, LocalDatabase db, SyncEngine sync)
    {
        _sync = sync;
        _session = session;
        _settings = settings;
        _server = server;
        _keys = keys;
        _refresh = refresh;
        _update = update;
        _voice = voice;
        _duty = duty;
        _permissions = permissions;
        _db = db;
    }

    public BrandingInfo Branding { get; } = new();
    [ObservableProperty] private string? _companyDetails;
    [ObservableProperty] private string? _employeeText;
    [ObservableProperty] private string? _versionText;
    [ObservableProperty] private string? _deviceIdText;
    [ObservableProperty] private string? _serverText;
    [ObservableProperty] private string? _settingsVersionText;
    [ObservableProperty] private string? _offlineUntilText;
    [ObservableProperty] private bool _voiceEnabled;
    [ObservableProperty] private bool _voiceAllowed;
    [ObservableProperty] private PermissionSnapshot? _permissionStatus;

    partial void OnVoiceEnabledChanged(bool value) => _voice.UserEnabled = value;

    public override async Task OnAppearingAsync()
    {
        await Branding.LoadAsync(_refresh);
        var (company, _) = await _refresh.GetCompanyAsync();
        CompanyDetails = company == null ? null : string.Join("\n", new[] { company.Address, company.Phone, company.Email, company.Website,
            company.SupportContact is { Length: > 0 } sc ? LocalizationManager.T("Settings_Support") + ": " + sc : null }.Where(s => !string.IsNullOrWhiteSpace(s)));
        await _session.ReloadAsync();
        EmployeeText = $"{_session.Profile?.FullName} ({_session.Session?.EmployeeCode}) {_session.Profile?.Designation}".Trim();
        VersionText = $"{AppInfo.Current.VersionString} ({AppInfo.Current.BuildString})";
        DeviceIdText = (await _keys.GetDeviceIdAsync()).ToString();
        ServerText = _server.BaseUri + (string.IsNullOrEmpty(_server.CertificatePinSha256) ? "" : " 🔒");
        SettingsVersionText = (await _settings.GetAsync()).Version.ToString(System.Globalization.CultureInfo.InvariantCulture);
        OfflineUntilText = _session.Session?.OfflineUntilUtc is DateTime u && u > DateTime.MinValue ? Local(u) : LocalizationManager.T("Common_Never");
        VoiceAllowed = _voice.AllowedByPolicy;
        VoiceEnabled = _voice.UserEnabled;
        PermissionStatus = _permissions.Get();
    }

    public IReadOnlyList<string> LanguageNames => LocalizationManager.Names;

    public int LanguageIndex
    {
        get => LocalizationManager.Instance.CurrentIndex;
        set
        {
            if (value == LocalizationManager.Instance.CurrentIndex) return;
            LocalizationManager.Instance.CurrentIndex = value;
            OnPropertyChanged();
            _ = OnAppearingAsync();
        }
    }

    [RelayCommand]
    private Task CheckUpdateAsync() => UpdateUi.PromptAndInstallAsync(_update, this, userInitiated: true);

    [RelayCommand]
    private async Task QuickUnlockAsync()
    {
        await _db.SetStateAsync(StateKeys.UnlockSetupDone, "");
        await AppFlow.GoAsync(Routes.UnlockSetup);
    }

    [RelayCommand]
    private async Task PermissionsAsync()
    {
        await _db.SetStateAsync(StateKeys.DisclosureAccepted, "");
        await AppFlow.GoAsync(Routes.Disclosure);
    }

    [RelayCommand]
    private void OpenAppSettings() => _permissions.OpenAppSettings();

    [RelayCommand]
    private async Task LogoutAsync()
    {
        var active = await _duty.GetActiveAsync();
        if (active != null)
        {
            if (!await Dialogs.ConfirmAsync(LocalizationManager.T("Settings_LogoutOnDuty"))) return;
            await _duty.EndAsync(DutyService.EndReasonLogout, null);
        }
        else if (!await Dialogs.ConfirmAsync(LocalizationManager.T("Settings_LogoutConfirm"))) return;
        await RunAsync(async () =>
        {
            // Last chance to upload with the current tokens; anything left stays queued for this employee's next sign-in.
            await _sync.RunAsync("logout", force: true, CancellationToken.None);
            await _session.LogoutAsync(CancellationToken.None);
        });
    }
}
