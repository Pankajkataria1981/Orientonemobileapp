using Microsoft.Extensions.Logging;
using Orient.Domain;
using Orient.Mobile.Data;
using Orient.Mobile.Services.Business;
using Orient.Mobile.Services.Enterprise;
using Orient.Mobile.Services.Sync;

namespace Orient.Mobile.Services;

/// <summary>
/// Navigation flow: Splash → Server setup (first run) → Login/Unlock → Change password → Location disclosure →
/// Quick-unlock setup → Home. Also starts the background machinery once the employee is signed in.
/// </summary>
public sealed class AppFlow
{
    private readonly ServerConfig _server;
    private readonly SessionService _session;
    private readonly LocalDatabase _db;
    private readonly SettingsService _settings;
    private readonly SyncEngine _sync;
    private readonly DataRefreshService _refresh;
    private readonly DutyService _duty;
    private readonly AppUpdateService _update;
    private readonly AppState _state;
    private readonly AccessService _access;
    private readonly EnterpriseSync _enterprise;
    private readonly DeviceMonitoringService _monitor;
    private readonly ILocalNotificationService _notifications;
    private readonly ILogger<AppFlow> _log;
    private bool _backgroundStarted;

    public AppFlow(ServerConfig server, SessionService session, LocalDatabase db, SettingsService settings, SyncEngine sync,
        DataRefreshService refresh, DutyService duty, AppUpdateService update, AppState state, AccessService access, EnterpriseSync enterprise,
        DeviceMonitoringService monitor, ILocalNotificationService notifications, ILogger<AppFlow> log)
    {
        _server = server;
        _session = session;
        _db = db;
        _settings = settings;
        _sync = sync;
        _refresh = refresh;
        _duty = duty;
        _update = update;
        _state = state;
        _access = access;
        _enterprise = enterprise;
        _monitor = monitor;
        _notifications = notifications;
        _log = log;
        _session.SignedIn += (_, _) => OnSignedIn();
        _session.SignedOut += async (_, reason) =>
        {
            WipeSharedCache();
            await GoAsync(Routes.Login);
            if (reason != "Logout")
                await Dialogs.AlertAsync(reason == Orient.Contracts.ErrorCodes.DeviceRevoked
                    ? LocalizationManager.T("Err_DeviceRevoked") : LocalizationManager.F("Err_SignedOut", reason));
        };
    }

    public static Task GoAsync(string route, IDictionary<string, object>? parameters = null) =>
        MainThread.InvokeOnMainThreadAsync(() => parameters == null
            ? Shell.Current.GoToAsync($"//{route}")
            : Shell.Current.GoToAsync($"//{route}", parameters));

    public static Task PushAsync(string route, IDictionary<string, object>? parameters = null) =>
        MainThread.InvokeOnMainThreadAsync(() => parameters == null
            ? Shell.Current.GoToAsync(route)
            : Shell.Current.GoToAsync(route, parameters));

    /// <summary>Decides the first screen.</summary>
    public async Task StartAsync()
    {
        try
        {
            await _db.GetAsync();
            await _settings.LoadAsync();
            await _session.ReloadAsync();
            await _state.RefreshAsync();
            await _access.EnsureLoadedAsync();
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Startup failed");
        }
        if (!_server.IsConfigured) { await GoAsync(Routes.ServerSetup); return; }
        if (_session.HasStoredSession) { await GoAsync(Routes.Unlock); return; }
        await GoAsync(Routes.Login);
    }

    /// <summary>After any successful sign-in/unlock: walk the onboarding steps that are still open.</summary>
    public async Task ContinueAfterAuthAsync()
    {
        if (_session.Session?.MustChangePassword == true) { await GoAsync(Routes.ChangePassword); return; }
        if (string.IsNullOrEmpty(await _db.GetStateAsync(StateKeys.DisclosureAccepted))) { await GoAsync(Routes.Disclosure); return; }
        if (string.IsNullOrEmpty(await _db.GetStateAsync(StateKeys.UnlockSetupDone))) { await GoAsync(Routes.UnlockSetup); return; }
        await GoAsync(Routes.Home);
    }

    private void OnSignedIn()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (!_backgroundStarted)
                {
                    _backgroundStarted = true;
                    _sync.Start();
                    _sync.UpdateAvailable += (_, _) => _ = _update.CheckAsync(CancellationToken.None);
                    _notifications.EnsureChannels();
                    _monitor.Start();
                }
                _access.Invalidate();
                await _access.EnsureLoadedAsync();
                // Design §1.5: after an online sign-in the permission snapshot is downloaded (RequirePermissionRefreshAtLogin);
                // offline the cached snapshot is used until its ValidUntilUtc.
                if (Connectivity.Current.NetworkAccess == NetworkAccess.Internet
                    && (_settings.Current.GetBool(SettingKeys.RequirePermissionRefreshAtLogin) || !_access.HasSnapshot))
                    await _access.RefreshAsync(CancellationToken.None);
                await _duty.EnsureTrackingStateAsync();
                await _monitor.CheckDeviceIndicatorsAsync(force: false);
                await _refresh.RefreshAllAsync(CancellationToken.None);
                await _enterprise.RefreshCachesAsync(CancellationToken.None);
                await _enterprise.RegisterPushTokenAsync(CancellationToken.None);
                _sync.Trigger("login", force: true);
                await _update.CheckAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Post sign-in work failed");
            }
        });
    }

    /// <summary>App resumed from background.</summary>
    public void OnResume()
    {
        if (!_session.IsUnlocked) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await _duty.EnsureTrackingStateAsync();
                await _state.RefreshAsync();
                _sync.Trigger("resume");
            }
            catch (Exception ex) { _log.LogWarning(ex, "Resume handling failed"); }
        });
    }

    /// <summary>Viewer copies (salary slips, message attachments) never outlive the session.</summary>
    private void WipeSharedCache()
    {
        try
        {
            var dir = Path.Combine(FileSystem.CacheDirectory, "shared");
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.LogInformation("Shared cache wipe: {Err}", ex.Message); }
    }
}
