using Microsoft.Extensions.Logging;
using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Core.Enterprise;
using Orient.Mobile.Data;
using Orient.Mobile.Services.Api;

namespace Orient.Mobile.Services.Enterprise;

/// <summary>
/// Device security monitoring during an open duty (design §3/§9):
/// connectivity events (OS network callbacks + API transport failures + delayed sync), GPS integrity events (extends the
/// tracking diagnostics: permission revoked vs location services off vs no fix vs low accuracy vs background restricted,
/// restored) and root/debug indicators. Everything is queued durably via <see cref="SecurityEventService"/>.
/// Causes are only stated when known; coordinates only from real fixes; losses are displayed as
/// "Connectivity interrupted — reason not confirmed".
/// </summary>
public sealed class DeviceMonitoringService
{
    public const int LocationLostNotificationId = 4201;
    private static readonly TimeSpan SyncDelayThreshold = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan DeviceCheckInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan MockReportThrottle = TimeSpan.FromMinutes(10);

    private readonly INetworkMonitor _network;
    private readonly ApiClient _api;
    private readonly SecurityEventService _events;
    private readonly SettingsService _settings;
    private readonly AppState _state;
    private readonly LocalDatabase _db;
    private readonly ILocalNotificationService _notifications;
    private readonly IDeviceSecurityProbe _deviceProbe;
    private readonly ILocationStateProbe _locationProbe;
    private readonly ILogger<DeviceMonitoringService> _log;
    private readonly ConnectivityTracker _connectivity = new();
    private readonly GpsIntegrityMonitor _gps = new();
    private readonly SemaphoreSlim _gpsLock = new(1, 1);
    private readonly object _connLock = new();
    private Guid? _gpsDutyId;
    private DateTime _lastMockReportUtc = DateTime.MinValue;
    private bool _started;
    /// <summary>Network callbacks right after registration describe the existing state, not changes.</summary>
    private DateTime _baselineUntilUtc = DateTime.MaxValue;

    public DeviceMonitoringService(INetworkMonitor network, ApiClient api, SecurityEventService events, SettingsService settings, AppState state,
        LocalDatabase db, ILocalNotificationService notifications, IDeviceSecurityProbe deviceProbe, ILocationStateProbe locationProbe,
        ILogger<DeviceMonitoringService> log)
    {
        _network = network;
        _api = api;
        _events = events;
        _settings = settings;
        _state = state;
        _db = db;
        _notifications = notifications;
        _deviceProbe = deviceProbe;
        _locationProbe = locationProbe;
        _log = log;
    }

    private bool DutyOpen => _state.DutyActive;
    private Guid? DutyId => _state.ActiveDutySessionId;

    public void Start()
    {
        if (_started) return;
        _started = true;
        try
        {
            _network.Changed += (_, obs) => _ = OnNetworkAsync(obs);
            // MAUI's cross-platform event as a second trigger; the tracker ignores observations without a change.
            Connectivity.Current.ConnectivityChanged += (_, _) => _ = OnNetworkAsync(_network.Current());
            _api.TransportFailed += (_, f) => _ = OnTransportFailureAsync(f);
            _api.ServerContact += (_, _) => { lock (_connLock) _connectivity.ApiSucceeded(); };
            _network.Start();
            lock (_connLock) _connectivity.Observe(_network.Current()); // baseline only
            _baselineUntilUtc = DateTime.UtcNow.AddSeconds(10);
        }
        catch (Exception ex) { _log.LogWarning(ex, "Connectivity monitor could not start"); }
    }

    // ------------------------------------------------------------------ connectivity

    private async Task OnNetworkAsync(NetworkObservation obs)
    {
        try
        {
            IReadOnlyList<ConnectivityChange> changes;
            lock (_connLock) changes = _connectivity.Observe(obs);
            if (DateTime.UtcNow < _baselineUntilUtc) return; // still settling the initial state
            if (changes.Count == 0 || !DutyOpen || !_settings.Current.GetBool(SettingKeys.DetectConnectivityLoss)) return;
            foreach (var c in changes) await _events.EnqueueConnectivityAsync(c, _state.PendingTransactions, DutyId);
        }
        catch (Exception ex) { _log.LogWarning(ex, "Recording a connectivity event failed"); }
    }

    private async Task OnTransportFailureAsync(TransportFailure f)
    {
        try
        {
            if (!DutyOpen || !_settings.Current.GetBool(SettingKeys.DetectConnectivityLoss)) return;
            ConnectivityChange? change;
            lock (_connLock)
            {
                var internet = _connectivity.Current?.InternetValidated ?? Connectivity.Current.NetworkAccess == NetworkAccess.Internet;
                // No response while the OS has no internet: already covered by InternetUnavailable — nothing new to claim.
                if (f.Unreachable && !internet) return;
                change = _connectivity.ApiFailure(serverUnreachable: f.Unreachable, f.Diagnostic, DateTime.UtcNow);
            }
            if (change != null) await _events.EnqueueConnectivityAsync(change, _state.PendingTransactions, DutyId);
        }
        catch (Exception ex) { _log.LogWarning(ex, "Recording an API failure event failed"); }
    }

    /// <summary>Called after every sync run: records SyncDelayed once when items wait too long.</summary>
    public async Task AfterSyncAsync(bool success, int pending, DateTime? lastSuccessUtc)
    {
        try
        {
            ConnectivityChange? change = null;
            lock (_connLock)
            {
                if (success) _connectivity.SyncSucceeded();
                else if (DutyOpen && _settings.Current.GetBool(SettingKeys.DetectConnectivityLoss))
                    change = _connectivity.CheckSyncDelay(pending, lastSuccessUtc, DateTime.UtcNow, SyncDelayThreshold);
            }
            if (change != null) await _events.EnqueueConnectivityAsync(change, pending, DutyId);
        }
        catch (Exception ex) { _log.LogWarning(ex, "Sync delay check failed"); }
    }

    // ------------------------------------------------------------------ GPS integrity

    /// <summary>
    /// Called by the tracking service on every fix and every watchdog tick. <paramref name="lastFix"/> must be a real fix
    /// (or null); <paramref name="fixRecent"/> = a fix arrived within the expected window.
    /// </summary>
    public async Task ObserveLocationAsync(Guid dutySessionId, bool fixRecent, GeoFix? lastFix)
    {
        if (!_settings.Current.GetBool(SettingKeys.GPSIntegrityCheckEnabled)) return;
        await _gpsLock.WaitAsync();
        try
        {
            if (_gpsDutyId != dutySessionId)
            {
                _gps.Reset();
                _gpsDutyId = dutySessionId;
            }
            var obs = _locationProbe.Probe(fixRecent, fixRecent ? lastFix?.AccuracyMeters : null,
                fixRecent ? lastFix?.Latitude : null, fixRecent ? lastFix?.Longitude : null);
            var threshold = _settings.Current.GetInt(SettingKeys.LocationAccuracyThreshold, 10, 10_000);
            var changes = _gps.Observe(obs, threshold);
            foreach (var c in changes) await _events.EnqueueGpsAsync(c, dutySessionId);
            var loss = changes.FirstOrDefault(c => c.IsLoss);
            if (loss != null) NotifyLocationLost(loss);
            else if (changes.Any(c => c.EventType == GpsIntegrityEventTypes.LocationRestored)) CancelLocationLostNotification();

            if (fixRecent && lastFix is { IsMock: true } mock && _settings.Current.GetBool(SettingKeys.DetectMockLocation)
                && DateTime.UtcNow - _lastMockReportUtc > MockReportThrottle)
            {
                _lastMockReportUtc = DateTime.UtcNow;
                // A single mock flag is a risk signal, never proof (server caps it at "Suspicious").
                await _events.EnqueueGpsAsync(new GpsIntegrityChange(GpsIntegrityEventTypes.MockLocationFlag, GpsIntegrityCause.Unknown, false,
                    "IsMock", mock.Latitude, mock.Longitude, mock.AccuracyMeters), dutySessionId);
            }
        }
        catch (Exception ex) { _log.LogWarning(ex, "GPS integrity check failed"); }
        finally { _gpsLock.Release(); }
    }

    private void NotifyLocationLost(GpsIntegrityChange loss)
    {
        var body = loss.EventType switch
        {
            GpsIntegrityEventTypes.PermissionRevoked or GpsIntegrityEventTypes.PermissionDenied => LocalizationManager.T("GpsLost_Permission"),
            GpsIntegrityEventTypes.LocationServiceOff => LocalizationManager.T("GpsLost_ServicesOff"),
            _ => LocalizationManager.T("GpsLost_NoFix")
        };
        try { _notifications.Show(LocationLostNotificationId, NotificationChannels.Important, LocalizationManager.T("GpsLost_Title"), body); }
        catch (Exception ex) { _log.LogWarning(ex, "Location-lost notification failed"); }
    }

    private void CancelLocationLostNotification()
    {
        // The next successful fix simply leaves the old notification; a restored notice replaces it.
        try { _notifications.Show(LocationLostNotificationId, NotificationChannels.Normal, LocalizationManager.T("GpsRestored_Title"), LocalizationManager.T("GpsRestored_Body")); }
        catch (Exception ex) { _log.LogWarning(ex, "Location-restored notification failed"); }
    }

    // ------------------------------------------------------------------ device indicators

    /// <summary>Root / debug indicators: reported when the indicator set changes (and at most every 6 h unless forced).</summary>
    public async Task CheckDeviceIndicatorsAsync(bool force)
    {
        try
        {
            if (!_settings.Current.GetBool(SettingKeys.DeviceIntegrityCheckEnabled)) return;
            var last = await _db.GetStateTimeAsync(StateKeys.DeviceIndicatorCheckedUtc);
            if (!force && last.HasValue && DateTime.UtcNow - last.Value < DeviceCheckInterval) return;
            var indicators = DeviceIndicators.Evaluate(_deviceProbe.Probe());
            var fp = DeviceIndicators.Fingerprint(indicators);
            var previous = await _db.GetStateAsync(StateKeys.DeviceIndicatorFingerprint);
            await _db.SetStateTimeAsync(StateKeys.DeviceIndicatorCheckedUtc, DateTime.UtcNow);
            if (string.Equals(previous ?? "", fp, StringComparison.Ordinal)) return;
            foreach (var i in indicators) await _events.EnqueueDeviceAsync(i, DutyId);
            await _db.SetStateAsync(StateKeys.DeviceIndicatorFingerprint, fp);
        }
        catch (Exception ex) { _log.LogWarning(ex, "Device indicator check failed"); }
    }
}
