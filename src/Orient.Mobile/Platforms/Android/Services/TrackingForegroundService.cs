using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Gms.Location;
using Android.Locations;
using Android.OS;
using AndroidX.Core.App;
using Microsoft.Extensions.Logging;
using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services;
using Orient.Mobile.Services.Business;
using ALocation = Android.Locations.Location;

namespace Orient.Mobile.Droid;

/// <summary>
/// Foreground location service (foregroundServiceType="location") with two modes, selected on every start intent:
///  • DUTY — an active duty session: fixes tagged with the duty session, on-duty interval (GPSUpdateIntervalSeconds),
///    GPS integrity monitoring, and auto-end when the duty window expires.
///  • SAFETY (off-duty) — no duty session (DutySessionId null), slower interval (GPSUpdateIntervalOffDutySeconds);
///    runs whenever the employee is signed in and both GPSTrackingEnabled and OffDutyTrackingEnabled are set.
/// Shows the persistent location notification with the time of the last fix. Each tick: real fix → LocalGpsPoint; no
/// fix within the expected time → a diagnostic row (never invented coordinates); then a GPS batch upload is requested.
/// Intervals come from server settings; the employee cannot change them.
/// </summary>
[Service(Name = "com.orientfashions.fieldforce.TrackingForegroundService", Exported = false,
    ForegroundServiceType = ForegroundService.TypeLocation)]
public sealed class TrackingForegroundService : Service
{
    public const string ExtraDutyId = "orient.duty_id";
    public const string ActionStop = "com.orientfashions.fieldforce.action.STOP_TRACKING";
    private const int NotificationId = 4101;
    public const string ChannelId = "orient_tracking";

    public static bool IsRunning { get; private set; }

    private IServiceProvider? _services;
    private ILogger? _log;
    private Guid _dutyId;
    private IFusedLocationProviderClient? _fused;
    private FusedCallback? _fusedCallback;
    private ManagerListener? _managerListener;
    private System.Threading.Timer? _watchdog;
    private int _intervalSeconds = 300;
    private DateTime _lastFixUtc = DateTime.MinValue;
    private DateTime _lastWrittenUtc = DateTime.MinValue;
    private DateTime _lastDiagnosticUtc = DateTime.MinValue;
    private GeoFix? _lastFix;
    private bool _stopping;
    private readonly SemaphoreSlim _tickLock = new(1, 1);

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == ActionStop)
        {
            StopTracking();
            return StartCommandResult.NotSticky;
        }

        // Must call startForeground promptly (within ~5 s of startForegroundService).
        StartAsForeground(null);
        IsRunning = true;

        var idText = intent?.GetStringExtra(ExtraDutyId);
        _ = ConfigureAsync(Guid.TryParse(idText, out var id) ? id : (Guid?)null);
        // STICKY: if the OS kills the process, it may recreate the service with a null intent; we then reload the mode.
        return StartCommandResult.Sticky;
    }

    /// <summary>
    /// Picks the tracking mode from current state: an active duty → "duty" mode (on-duty interval, fixes tagged with the
    /// duty session); otherwise, if the server still enables off-duty safety tracking → "safety" mode (slower interval,
    /// no duty session); otherwise the service stops. Called on every start intent, so duty start/end re-selects the mode.
    /// </summary>
    private async Task ConfigureAsync(Guid? requestedDutyId)
    {
        try
        {
            _services ??= IPlatformApplication.Current?.Services;
            if (_services == null) { StopTracking(); return; }
            _log ??= _services.GetService<ILoggerFactory>()?.CreateLogger("Tracking");
            _stopping = false;
            var duty = _services.GetRequiredService<DutyService>();
            var settings = await _services.GetRequiredService<SettingsService>().GetAsync();
            var recorder = _services.GetRequiredService<TrackingRecorder>();
            var active = await duty.GetActiveAsync();

            // Tear down any current updates/watchdog before (re)selecting a mode so the interval switch takes effect.
            StopLocationUpdates();
            _watchdog?.Dispose();
            _watchdog = null;

            if (active != null)
            {
                _dutyId = active.DutySessionId;
                _intervalSeconds = Math.Max(30, settings.GpsIntervalSeconds);
                await recorder.RecordDiagnosticAsync(TrackingEventType.ServiceStarted, _dutyId);
                if (await recorder.DutyWindowExpiredAsync(_dutyId))
                {
                    // Ends the duty, which switches us to off-duty safety mode (or stops) — do not continue this pass.
                    await duty.EndAsync(DutyService.EndReasonWindowExpired, null);
                    return;
                }
            }
            else if (settings.GpsTrackingEnabled && settings.OffDutyTrackingEnabled)
            {
                _dutyId = Guid.Empty; // off-duty safety mode: no duty session
                _intervalSeconds = Math.Max(60, settings.GpsIntervalOffDutySeconds);
                await recorder.RecordDiagnosticAsync(TrackingEventType.ServiceStarted, null);
            }
            else
            {
                _log?.LogInformation("No active duty and off-duty tracking disabled; stopping tracking service");
                StopTracking();
                return;
            }

            _lastFixUtc = DateTime.MinValue; // let the first fix record promptly after a mode switch
            StartLocationUpdates();
            if (_dutyId != Guid.Empty)
                _ = _services.GetService<Orient.Mobile.Services.Enterprise.DeviceMonitoringService>()?.CheckDeviceIndicatorsAsync(force: false);
            // Watchdog: no fix within 2 intervals ⇒ diagnostic; in duty mode it also enforces the duty window.
            _watchdog = new System.Threading.Timer(_ => _ = WatchdogAsync(), null, TimeSpan.FromSeconds(_intervalSeconds * 2), TimeSpan.FromSeconds(_intervalSeconds));
        }
        catch (Exception ex)
        {
            _log?.LogError(ex, "Tracking service configuration failed");
        }
    }

    /// <summary>The duty session to tag fixes with, or null in off-duty safety mode.</summary>
    private Guid? CurrentSession => _dutyId == Guid.Empty ? null : _dutyId;

    private void StartLocationUpdates()
    {
        var intervalMs = _intervalSeconds * 1000L;
        if (AndroidLocationService.PlayServicesAvailable(this))
        {
            _fused = LocationServices.GetFusedLocationProviderClient(this);
            var request = new Android.Gms.Location.LocationRequest.Builder(Priority.PriorityHighAccuracy, intervalMs)
                .SetMinUpdateIntervalMillis(Math.Max(15_000L, intervalMs / 2))
                .SetMaxUpdateDelayMillis(intervalMs) // no batching beyond one interval
                .SetWaitForAccurateLocation(false)
                .Build();
            _fusedCallback = new FusedCallback(this);
            _fused.RequestLocationUpdates(request, _fusedCallback, Looper.MainLooper);
        }
        else
        {
            var lm = (LocationManager?)GetSystemService(LocationService);
            if (lm == null) return;
            _managerListener = new ManagerListener(this);
            if (lm.IsProviderEnabled(LocationManager.GpsProvider))
                lm.RequestLocationUpdates(LocationManager.GpsProvider, intervalMs, 0, _managerListener, Looper.MainLooper);
            if (lm.IsProviderEnabled(LocationManager.NetworkProvider))
                lm.RequestLocationUpdates(LocationManager.NetworkProvider, intervalMs, 0, _managerListener, Looper.MainLooper);
        }
    }

    private void StopLocationUpdates()
    {
        try
        {
            if (_fused != null && _fusedCallback != null) _fused.RemoveLocationUpdates(_fusedCallback);
            if (_managerListener != null) ((LocationManager?)GetSystemService(LocationService))?.RemoveUpdates(_managerListener);
        }
        catch (Exception ex) { _log?.LogWarning("Removing location updates failed: {Err}", ex.Message); }
        _fused = null;
        _fusedCallback = null;
        _managerListener = null;
    }

    internal void OnLocation(ALocation location)
    {
        _ = HandleFixAsync(location.ToGeoFix(_fused != null ? "fused" : location.Provider));
    }

    private async Task HandleFixAsync(GeoFix fix)
    {
        if (_services == null || _stopping) return;
        // Throttle: at most one stored point per ~interval (providers may deliver more often).
        if (DateTime.UtcNow - _lastWrittenUtc < TimeSpan.FromSeconds(_intervalSeconds * 0.8)) { _lastFixUtc = DateTime.UtcNow; return; }
        if (!await _tickLock.WaitAsync(0)) return;
        using var wake = AcquireWakeLock();
        try
        {
            var recorder = _services.GetRequiredService<TrackingRecorder>();
            await recorder.RecordFixAsync(fix, CurrentSession);
            _lastFixUtc = _lastWrittenUtc = DateTime.UtcNow;
            _lastFix = fix;
            UpdateNotification(DateTime.Now);
            recorder.RequestUpload();
            // GPS integrity (design §3) is a duty-mode concern (alerts tie to a duty session); skip off duty.
            if (_dutyId != Guid.Empty)
            {
                var monitor = _services.GetService<Orient.Mobile.Services.Enterprise.DeviceMonitoringService>();
                if (monitor != null) await monitor.ObserveLocationAsync(_dutyId, fixRecent: true, fix);
            }
        }
        catch (Exception ex) { _log?.LogError(ex, "Recording fix failed"); }
        finally { _tickLock.Release(); }
    }

    private async Task WatchdogAsync()
    {
        if (_services == null || _stopping) return;
        try
        {
            var recorder = _services.GetRequiredService<TrackingRecorder>();
            if (_dutyId != Guid.Empty)
            {
                if (await recorder.DutyWindowExpiredAsync(_dutyId))
                {
                    // Ends the duty, which switches to off-duty safety mode (or stops) — stop this watchdog pass.
                    await _services.GetRequiredService<DutyService>().EndAsync(DutyService.EndReasonWindowExpired, null);
                    return;
                }
                // GPS integrity: permission revoked vs location off vs no fix vs background restricted (duty mode only).
                var monitor = _services.GetService<Orient.Mobile.Services.Enterprise.DeviceMonitoringService>();
                if (monitor != null) await monitor.ObserveLocationAsync(_dutyId, (DateTime.UtcNow - _lastFixUtc) <= TimeSpan.FromSeconds(_intervalSeconds * 2), _lastFix);
            }
            var since = DateTime.UtcNow - _lastFixUtc;
            if (since > TimeSpan.FromSeconds(_intervalSeconds * 2) && DateTime.UtcNow - _lastDiagnosticUtc > TimeSpan.FromSeconds(_intervalSeconds * 2))
            {
                _lastDiagnosticUtc = DateTime.UtcNow;
                var location = _services.GetRequiredService<ILocationService>();
                var type = !location.IsLocationEnabled() ? TrackingEventType.LocationServicesOff
                    : AndroidX.Core.Content.ContextCompat.CheckSelfPermission(this, Android.Manifest.Permission.AccessFineLocation) != Permission.Granted
                        ? TrackingEventType.PermissionDenied : TrackingEventType.GpsUnavailable;
                await recorder.RecordDiagnosticAsync(type, CurrentSession);
                recorder.RequestUpload();
            }
        }
        catch (Exception ex) { _log?.LogError(ex, "Tracking watchdog failed"); }
    }

    private void StopTracking()
    {
        _stopping = true;
        _watchdog?.Dispose();
        _watchdog = null;
        StopLocationUpdates();
        IsRunning = false;
        if (OperatingSystem.IsAndroidVersionAtLeast(24)) StopForeground(StopForegroundFlags.Remove);
        StopSelf();
    }

    public override void OnDestroy()
    {
        _watchdog?.Dispose();
        StopLocationUpdates();
        IsRunning = false;
        base.OnDestroy();
    }

    // ------------------------------------------------------------------ notification

    private void StartAsForeground(DateTime? lastFixLocal)
    {
        EnsureChannel(this);
        var notification = BuildNotification(lastFixLocal);
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            StartForeground(NotificationId, notification, ForegroundService.TypeLocation);
        else
            StartForeground(NotificationId, notification);
    }

    private void UpdateNotification(DateTime lastFixLocal)
    {
        var nm = NotificationManagerCompat.From(this);
        if (OperatingSystem.IsAndroidVersionAtLeast(33)
            && AndroidX.Core.Content.ContextCompat.CheckSelfPermission(this, Android.Manifest.Permission.PostNotifications) != Permission.Granted)
            return;
        nm?.Notify(NotificationId, BuildNotification(lastFixLocal));
    }

    private Notification BuildNotification(DateTime? lastFixLocal)
    {
        var open = PackageManager?.GetLaunchIntentForPackage(PackageName!) ?? new Intent(this, typeof(MainActivity));
        open.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        var pending = PendingIntent.GetActivity(this, 0, open, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        var text = lastFixLocal.HasValue
            ? LocalizationManager.F("Tracking_NotificationLastFix", lastFixLocal.Value.ToString("HH:mm"))
            : LocalizationManager.T("Tracking_NotificationWaiting");
        var builder = new NotificationCompat.Builder(this, ChannelId);
        builder.SetContentTitle(LocalizationManager.T("Tracking_NotificationTitle"));
        builder.SetContentText(text);
        builder.SetSmallIcon(Resource.Drawable.ic_stat_tracking);
        builder.SetOngoing(true);
        builder.SetOnlyAlertOnce(true);
        builder.SetCategory(NotificationCompat.CategoryService);
        builder.SetForegroundServiceBehavior(NotificationCompat.ForegroundServiceImmediate);
        builder.SetContentIntent(pending);
        return builder.Build()!;
    }

    public static void EnsureChannel(Context ctx)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        var nm = (NotificationManager?)ctx.GetSystemService(NotificationService);
        if (nm?.GetNotificationChannel(ChannelId) != null) return;
        var channel = new NotificationChannel(ChannelId, LocalizationManager.T("Tracking_ChannelName"), NotificationImportance.Low)
        {
            Description = LocalizationManager.T("Tracking_ChannelDescription")
        };
        channel.SetShowBadge(false);
        nm?.CreateNotificationChannel(channel);
    }

    private WakeLockScope AcquireWakeLock() => new((PowerManager?)GetSystemService(PowerService));

    private sealed class WakeLockScope : IDisposable
    {
        private readonly PowerManager.WakeLock? _lock;
        public WakeLockScope(PowerManager? pm)
        {
            _lock = pm?.NewWakeLock(WakeLockFlags.Partial, "orient:tracking-tick");
            _lock?.Acquire(30_000); // bounded: released after the write or 30 s at most
        }
        public void Dispose()
        {
            try { if (_lock?.IsHeld == true) _lock.Release(); } catch (Exception) { }
        }
    }

    private sealed class FusedCallback : LocationCallback
    {
        private readonly TrackingForegroundService _svc;
        public FusedCallback(TrackingForegroundService svc) => _svc = svc;
        public override void OnLocationResult(LocationResult result)
        {
            var loc = result.LastLocation;
            if (loc != null) _svc.OnLocation(loc);
        }
    }

    private sealed class ManagerListener : Java.Lang.Object, Android.Locations.ILocationListener
    {
        private readonly TrackingForegroundService _svc;
        public ManagerListener(TrackingForegroundService svc) => _svc = svc;
        public void OnLocationChanged(ALocation location) => _svc.OnLocation(location);
        public void OnProviderDisabled(string provider) { }
        public void OnProviderEnabled(string provider) { }
        public void OnStatusChanged(string? provider, Availability status, Bundle? extras) { }
    }
}

/// <summary>Starts/stops the foreground service. Honest about OS refusals (returns false with the reason).</summary>
public sealed class AndroidTrackingController : ITrackingController
{
    public bool IsRunning => TrackingForegroundService.IsRunning;

    public bool Start(Guid dutySessionId, out string? error) => StartService(dutySessionId, out error);

    public bool StartSecurity(out string? error) => StartService(null, out error);

    private static bool StartService(Guid? dutySessionId, out string? error)
    {
        error = null;
        var ctx = Android.App.Application.Context;
        if (AndroidX.Core.Content.ContextCompat.CheckSelfPermission(ctx, Android.Manifest.Permission.AccessFineLocation) != Permission.Granted
            && AndroidX.Core.Content.ContextCompat.CheckSelfPermission(ctx, Android.Manifest.Permission.AccessCoarseLocation) != Permission.Granted)
        {
            error = LocalizationManager.T("Perm_LocationDenied");
            return false;
        }
        try
        {
            var intent = new Intent(ctx, typeof(TrackingForegroundService));
            if (dutySessionId.HasValue) intent.PutExtra(TrackingForegroundService.ExtraDutyId, dutySessionId.Value.ToString());
            AndroidX.Core.Content.ContextCompat.StartForegroundService(ctx, intent);
            return true;
        }
        catch (Exception ex)
        {
            // Android 12+: ForegroundServiceStartNotAllowedException when started from the background.
            error = ex.Message;
            return false;
        }
    }

    public void Stop()
    {
        var ctx = Android.App.Application.Context;
        try { ctx.StopService(new Intent(ctx, typeof(TrackingForegroundService))); }
        catch (Exception) { }
    }
}
