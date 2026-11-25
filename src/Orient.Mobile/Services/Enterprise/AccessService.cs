using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Core.Enterprise;
using Orient.Mobile.Data;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services.Api;

namespace Orient.Mobile.Services.Enterprise;

/// <summary>
/// Permission snapshot (GET access/me) — downloaded after online login, when heartbeat/sync report a different
/// AccessVersion, every PermissionCacheExpiryMinutes, and after any 403 FORBIDDEN. Stored in the encrypted DB with
/// ValidUntilUtc; expiry is evaluated with the trusted clock (SessionService.TrustedUtcNow). Drives the dynamic Home
/// menu and every page guard. Deny unless explicitly permitted.
/// </summary>
public sealed class AccessService
{
    private static readonly TimeSpan ForbiddenRefreshDebounce = TimeSpan.FromSeconds(30);

    private readonly LocalDatabase _db;
    private readonly ApiClient _api;
    private readonly SessionService _session;
    private readonly SettingsService _settings;
    private readonly AppState _state;
    private readonly ILogger<AccessService> _log;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private AccessSnapshot? _snapshot;
    private bool _loaded;
    private DateTime _lastForbiddenRefreshUtc = DateTime.MinValue;

    public event EventHandler? Changed;

    public AccessService(LocalDatabase db, ApiClient api, SessionService session, SettingsService settings, AppState state, ILogger<AccessService> log)
    {
        _db = db;
        _api = api;
        _session = session;
        _settings = settings;
        _state = state;
        _log = log;
        _api.Forbidden += (_, _) => OnForbidden();
        _session.SignedOut += async (_, _) =>
        {
            try { await ClearAsync(); } catch (Exception ex) { _log.LogWarning(ex, "Could not clear access snapshot"); }
        };
    }

    public AccessSnapshot? Snapshot => _snapshot;
    public bool HasSnapshot => _snapshot != null;
    public DateTime? TrustedNow => _session.TrustedUtcNow;
    public bool IsExpired => AccessRules.IsExpired(_snapshot, TrustedNow);
    public DateTime? ValidUntilUtc => _snapshot is { LegacyServer: false } s ? s.ValidUntilUtc : null;

    public async Task EnsureLoadedAsync()
    {
        if (_loaded) return;
        if (_session.Session == null) await _session.ReloadAsync(); // e.g. WorkManager job in a fresh process
        var conn = await _db.GetAsync();
        var row = await conn.FindAsync<LocalAccessSnapshot>(1);
        var before = _snapshot;
        _snapshot = row != null && (row.EmployeeId == 0 || row.EmployeeId == _session.EmployeeId) ? FromRow(row) : null;
        _loaded = true;
        if (before != null || _snapshot != null) Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Re-read the stored snapshot on the next use (after a sign-in, possibly by another employee).</summary>
    public void Invalidate() => _loaded = false;

    // ------------------------------------------------------------------ decisions

    public AccessDecision CanOpen(string menuKey)
    {
        // Ending an active duty must always stay possible (never blocked), even without duty permissions.
        if (menuKey == MenuKeys.Duty && _state.DutyActive) return AccessDecision.Allowed;
        return AccessRules.CanOpen(menuKey, _snapshot, TrustedNow);
    }

    public bool Has(string permission) => AccessRules.Has(permission, _snapshot, TrustedNow);

    public bool HasAny(params string[] permissions) => permissions.Any(Has);

    public IReadOnlyList<HomeMenuEntry> BuildMenu() =>
        AccessRules.BuildMenu(_snapshot, _settings.Current.GetBool(SettingKeys.DynamicMenuEnabled), TrustedNow,
            LocalizationManager.Instance.CurrentLanguage == "hi");

    // ------------------------------------------------------------------ refresh

    /// <summary>Called with the AccessVersion from heartbeat / sync status (null from older servers).</summary>
    public async Task OnServerAccessVersionAsync(int? serverVersion, CancellationToken ct)
    {
        await EnsureLoadedAsync();
        var recheck = _settings.Current.GetInt(SettingKeys.PermissionCacheExpiryMinutes, 0, 24 * 60);
        if (AccessRules.NeedsRefresh(_snapshot, serverVersion) || AccessRules.RecheckDue(_snapshot, DateTime.UtcNow, recheck))
            await RefreshAsync(ct);
    }

    /// <summary>Downloads access/me. Returns false when it could not be refreshed (cached snapshot keeps being used).</summary>
    public async Task<bool> RefreshAsync(CancellationToken ct)
    {
        await EnsureLoadedAsync();
        if (!await _refreshLock.WaitAsync(0, ct)) return false; // a refresh is already running
        try
        {
            MyAccessResponse? resp;
            try
            {
                resp = await _api.GetAsync<MyAccessResponse>(ApiRoutes.Access.Me, ct: ct);
            }
            catch (ApiException ex) when (ex.Kind == ApiErrorKind.Forbidden)
            {
                // The server refuses even access/me (e.g. mobile.use withdrawn): deny everything but the always-visible screens.
                var hours = _settings.Current.GetInt(SettingKeys.OfflinePermissionValidityHours, 1, 24 * 30);
                await SaveAsync(new AccessSnapshot(_snapshot?.AccessVersion ?? 0, Array.Empty<string>(), "self", Array.Empty<MenuItemDto>(),
                    DateTime.UtcNow.AddHours(hours), DateTime.UtcNow), null, DateTime.UtcNow);
                return true;
            }
            catch (ApiException ex) when (ex.Kind == ApiErrorKind.NotFound)
            {
                // Server without the access module: classic menu, server-side checks only.
                _log.LogInformation("access/me not available on this server; using the classic menu");
                await SaveAsync(new AccessSnapshot(0, Array.Empty<string>(), "self", Array.Empty<MenuItemDto>(), DateTime.MaxValue, DateTime.UtcNow, LegacyServer: true), null, DateTime.UtcNow);
                return true;
            }
            if (resp == null) return false;
            var snapshot = new AccessSnapshot(resp.AccessVersion, resp.Permissions.ToList(), resp.DataScope, resp.Menu.ToList(),
                DateTime.SpecifyKind(resp.ValidUntilUtc, DateTimeKind.Utc), DateTime.UtcNow);
            await SaveAsync(snapshot, resp.PermissionsHash, resp.ServerTimeUtc);
            return true;
        }
        catch (ApiException ex)
        {
            _log.LogInformation("Access refresh failed: {Err}", ex.ToString());
            return false;
        }
        finally { _refreshLock.Release(); }
    }

    private void OnForbidden()
    {
        if (DateTime.UtcNow - _lastForbiddenRefreshUtc < ForbiddenRefreshDebounce) return;
        _lastForbiddenRefreshUtc = DateTime.UtcNow;
        _ = Task.Run(async () =>
        {
            try { await RefreshAsync(CancellationToken.None); }
            catch (Exception ex) { _log.LogWarning(ex, "Access refresh after 403 failed"); }
        });
    }

    private async Task SaveAsync(AccessSnapshot s, string? hash, DateTime serverTimeUtc)
    {
        if (_session.Session == null) await _session.ReloadAsync();
        var conn = await _db.GetAsync();
        await conn.InsertOrReplaceAsync(new LocalAccessSnapshot
        {
            Id = 1, EmployeeId = _session.EmployeeId, AccessVersion = s.AccessVersion,
            PermissionsJson = JsonSerializer.Serialize(s.Permissions, ApiClient.Json),
            MenuJson = JsonSerializer.Serialize(s.Menu, ApiClient.Json),
            DataScope = s.DataScope, PermissionsHash = hash, ValidUntilUtc = s.ValidUntilUtc, ServerTimeUtc = serverTimeUtc,
            DownloadedUtc = s.DownloadedUtc, LegacyServer = s.LegacyServer
        });
        _snapshot = s;
        _loaded = true;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task ClearAsync()
    {
        var conn = await _db.GetAsync();
        await conn.DeleteAllAsync<LocalAccessSnapshot>();
        _snapshot = null;
        _loaded = true;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static AccessSnapshot? FromRow(LocalAccessSnapshot r)
    {
        try
        {
            var perms = JsonSerializer.Deserialize<List<string>>(r.PermissionsJson, ApiClient.Json) ?? new();
            var menu = JsonSerializer.Deserialize<List<MenuItemDto>>(r.MenuJson, ApiClient.Json) ?? new();
            return new AccessSnapshot(r.AccessVersion, perms, r.DataScope, menu, DateTime.SpecifyKind(r.ValidUntilUtc, DateTimeKind.Utc),
                DateTime.SpecifyKind(r.DownloadedUtc, DateTimeKind.Utc), r.LegacyServer);
        }
        catch (JsonException) { return null; }
    }
}
