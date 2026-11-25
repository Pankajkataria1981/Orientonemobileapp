using Microsoft.Extensions.Logging;
using Orient.Domain;
using P = Orient.Domain.Permissions;
using Orient.Mobile.Core.Enterprise;
using Orient.Mobile.Data;
using Orient.Mobile.Models.Local;
using Orient.Contracts;
using Orient.Mobile.Services.Api;

namespace Orient.Mobile.Services.Enterprise;

/// <summary>
/// Enterprise steps of a sync run, in the order of design §9 / Module 9:
/// connectivity (SyncEngine) → device permission check → queued transactions (SyncEngine outbox incl. leave/broadcast
/// operations + GPS) → security/audit events → broadcast inbox → access refresh (AccessVersion from status/heartbeat).
/// </summary>
public sealed class EnterpriseSync
{
    private const string PermissionStateKey = "security.permission_state";

    private readonly LeaveService _leave;
    private readonly BroadcastService _broadcasts;
    private readonly AccessService _access;
    private readonly SecurityEventService _events;
    private readonly DeviceMonitoringService _monitor;
    private readonly IPlatformPermissions _permissions;
    private readonly LocalDatabase _db;
    private readonly AppState _state;
    private readonly IPushTokenProvider _push;
    private readonly ApiClient _api;
    private readonly ILogger<EnterpriseSync> _log;

    public EnterpriseSync(LeaveService leave, BroadcastService broadcasts, AccessService access, SecurityEventService events,
        DeviceMonitoringService monitor, IPlatformPermissions permissions, LocalDatabase db, AppState state, IPushTokenProvider push,
        ApiClient api, ILogger<EnterpriseSync> log)
    {
        _push = push;
        _api = api;
        _leave = leave;
        _broadcasts = broadcasts;
        _access = access;
        _events = events;
        _monitor = monitor;
        _permissions = permissions;
        _db = db;
        _state = state;
        _log = log;
    }

    /// <summary>Sends one enterprise outbox row; returns a remark for Pending Uploads.</summary>
    public Task<string?> SendOutboxItemAsync(OutboxItem item, CancellationToken ct) =>
        item.OwnerType == EnterpriseOperations.BroadcastOwner ? _broadcasts.SendAsync(item, ct) : _leave.SendAsync(item, ct);

    /// <summary>Step 2: device permission check — a change of a location / notification permission is recorded once.</summary>
    public async Task CheckPermissionsAsync()
    {
        try
        {
            var p = _permissions.Get();
            var now = $"fine={p.FineLocation};background={p.BackgroundLocation};services={p.LocationServicesOn};notifications={p.Notifications};camera={p.Camera}";
            var before = await _db.GetStateAsync(PermissionStateKey);
            if (before == now) return;
            await _db.SetStateAsync(PermissionStateKey, now);
            if (string.IsNullOrEmpty(before)) return; // first baseline: nothing to compare with
            var changes = Diff(before, now);
            if (changes.Length == 0) return;
            await _events.EnqueueDeviceAsync(new DeviceIndicator(DeviceSecurityEventTypes.PermissionChanged,
                changes.Contains("→False", StringComparison.Ordinal) ? AlertSeverity.Warning : AlertSeverity.Info,
                "Device-reported permission change: " + changes), _state.ActiveDutySessionId);
            await _monitor.CheckDeviceIndicatorsAsync(force: false);
        }
        catch (Exception ex) { _log.LogWarning(ex, "Permission check failed"); }
    }

    private static string Diff(string before, string now)
    {
        var a = before.Split(';').Select(s => s.Split('=')).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
        var parts = new List<string>();
        foreach (var kv in now.Split(';').Select(s => s.Split('=')).Where(p => p.Length == 2))
            if (a.TryGetValue(kv[0], out var old) && old != kv[1]) parts.Add($"{kv[0]}: {old}→{kv[1]}");
        return string.Join(", ", parts);
    }

    /// <summary>Step 4: security / connectivity / GPS / audit events.</summary>
    public Task<int> UploadEventsAsync(bool force, CancellationToken ct) => _events.UploadAsync(force, ct);

    /// <summary>Step 5: broadcast inbox poll (local notification per new message).</summary>
    public async Task PollBroadcastsAsync(CancellationToken ct)
    {
        try { await _broadcasts.PollInboxAsync(ct); }
        catch (ApiException ex) when (!ex.IsTransient && ex.Kind is not (ApiErrorKind.NotSignedIn or ApiErrorKind.Unauthorized or ApiErrorKind.DeviceRevoked))
        {
            _log.LogInformation("Inbox poll skipped: {Err}", ex.Message);
        }
    }

    /// <summary>Step 6: access refresh when the server's AccessVersion differs (or the re-check interval passed).</summary>
    public async Task RefreshAccessAsync(int? serverAccessVersion, CancellationToken ct)
    {
        try { await _access.OnServerAccessVersionAsync(serverAccessVersion, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogInformation("Access refresh skipped: {Err}", ex.Message); }
    }

    /// <summary>
    /// After sign-in / manual refresh: download the caches the employee's permissions allow (leave masters, own requests,
    /// balance, approvals, inbox). Each part fails independently; cached data stays usable offline.
    /// </summary>
    public async Task RefreshCachesAsync(CancellationToken ct)
    {
        if (Connectivity.Current.NetworkAccess != NetworkAccess.Internet) return;
        async Task Safe(string name, Func<Task> a)
        {
            try { await a(); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogInformation("Refresh {Name} skipped: {Err}", name, ex.Message); }
        }
        if (_access.Has(P.LeaveApply)) await Safe("leave-masters", () => _leave.RefreshMastersAsync(ct));
        if (_access.HasAny(P.LeaveOwn, P.LeaveApply))
        {
            await Safe("leave-mine", () => _leave.RefreshMineAsync(ct));
            await Safe("leave-balance", () => _leave.RefreshBalanceAsync(ct));
        }
        if (_access.Has(P.LeaveApproveTeam)) await Safe("leave-approvals", () => _leave.RefreshApprovalsAsync(ct));
        if (_access.Has(P.BroadcastView)) await Safe("inbox", () => _broadcasts.PollInboxAsync(ct));
    }

    /// <summary>
    /// POST devices/push-token when a push provider is available. The shipped <see cref="NoPushTokenProvider"/> has none,
    /// so nothing is sent and the inbox is pulled instead.
    /// </summary>
    public async Task RegisterPushTokenAsync(CancellationToken ct)
    {
        if (!_push.IsSupported || Connectivity.Current.NetworkAccess != NetworkAccess.Internet) return;
        try
        {
            var token = await _push.GetTokenAsync(ct);
            if (string.IsNullOrWhiteSpace(token)) return;
            await _api.PostAsync(ApiRoutes.Devices.PushToken, new PushTokenRequest { PushToken = token, Provider = "fcm" }, ct: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogInformation("Push token registration skipped: {Err}", ex.Message); }
    }

    public async Task AfterRunAsync(bool success, int pending, DateTime? lastSuccessUtc)
    {
        await _monitor.AfterSyncAsync(success, pending, lastSuccessUtc);
        if (success)
        {
            try { await _events.PruneAsync(); } catch (Exception ex) { _log.LogInformation("Event prune failed: {Err}", ex.Message); }
        }
    }
}
