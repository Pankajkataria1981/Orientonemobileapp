using System.Collections.Concurrent;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Domain;

namespace Orient.Admin.Hubs;

/// <summary>
/// Live map hub (/hubs/tracking). Only users holding tracking.view.live may connect. Each connection is registered with
/// its data scope; the broadcaster pushes only changed rows and only to connections allowed to see them
/// (group "scope:all", group "scope:dept:{id}", or per connection for team/self scope).
/// </summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.TrackingViewLive)]
public sealed class TrackingHub(IScopeResolver scopes, LiveConnectionRegistry registry) : Hub
{
    public override async Task OnConnectedAsync()
    {
        var scope = await scopes.ResolveAsync(Context.User!, Context.ConnectionAborted);
        var employeeId = ClaimReader.EmployeeId(Context.User);
        registry.Add(Context.ConnectionId, new LiveConnection(scope, employeeId, Context, DateTime.UtcNow));
        if (scope.Kind == "all") await Groups.AddToGroupAsync(Context.ConnectionId, "scope:all");
        // Security review L-10: a dept-scoped viewer without a department joins no group (sees nothing), never "dept:-1".
        else if (scope.Kind == "dept" && scope.DepartmentId is { } dept) await Groups.AddToGroupAsync(Context.ConnectionId, "scope:dept:" + dept);
        await base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        registry.Remove(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }
}

public sealed record LiveConnection(DataScope Scope, int EmployeeId, HubCallerContext Context, DateTime ValidatedUtc);

public sealed class LiveConnectionRegistry
{
    private readonly ConcurrentDictionary<string, LiveConnection> _connections = new();
    public void Add(string id, LiveConnection c) => _connections[id] = c;
    public void Remove(string id) => _connections.TryRemove(id, out _);
    public void MarkValidated(string id) { if (_connections.TryGetValue(id, out var c)) _connections[id] = c with { ValidatedUtc = DateTime.UtcNow }; }
    public bool Any => !_connections.IsEmpty;
    public IReadOnlyList<KeyValuePair<string, LiveConnection>> Snapshot() => _connections.ToArray();
}

/// <summary>
/// Polls vw_AppLiveLocation every Tracking:PushIntervalSeconds while at least one map is open and pushes changed rows
/// ("locations") and removed employees ("removed") to the authorised groups/connections.
/// </summary>
public sealed class TrackingBroadcaster(
    IServiceScopeFactory scopeFactory,
    IHubContext<TrackingHub> hub,
    LiveConnectionRegistry registry,
    IOptions<TrackingPushOptions> options,
    ILogger<TrackingBroadcaster> logger) : BackgroundService
{
    private readonly Dictionary<int, (string Key, LiveMarker Marker)> _last = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Clamp(options.Value.PushIntervalSeconds, 5, 300));
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (!registry.Any) { _last.Clear(); continue; }
            try { await TickAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning(ex, "Live tracking push failed; will retry on next tick"); }
        }
    }

    /// <summary>
    /// Security review M-02: claims are fixed when the WebSocket opens, so every 60 s each connection's user is re-checked
    /// in the database (active, portal user, password not pending change, still holds tracking.view.live). Connections that
    /// fail are removed and aborted, so revoked users stop receiving live locations within about a minute.
    /// </summary>
    private async Task RevalidateAsync(CancellationToken ct)
    {
        var due = registry.Snapshot().Where(c => DateTime.UtcNow - c.Value.ValidatedUtc > TimeSpan.FromSeconds(60)).ToList();
        if (due.Count == 0) return;
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Orient.Admin.Data.Db>();
        var ids = due.Select(d => d.Value.EmployeeId).Distinct().ToArray();
        using var cn = await db.OpenAsync(ct);
        var allowed = (await Dapper.SqlMapper.QueryAsync<int>(cn, new Dapper.CommandDefinition(@"
SELECT e.EmployeeID
FROM dbo.AppEmployee AS e
JOIN dbo.AppUserCredential AS c ON c.EmployeeID = e.EmployeeID
WHERE e.EmployeeID IN @ids AND e.IsActive = 1 AND c.IsPortalUser = 1 AND c.MustChangePassword = 0
  AND (c.LockoutEndUtc IS NULL OR c.LockoutEndUtc < SYSUTCDATETIME())
  AND EXISTS (SELECT 1 FROM dbo.AppUserRole AS ur
              JOIN dbo.AppRolePermission AS rp ON rp.RoleID = ur.RoleID
              JOIN dbo.AppPermission AS p ON p.PermissionID = rp.PermissionID
              WHERE ur.EmployeeID = e.EmployeeID AND p.PermissionCode = @perm)",
            new { ids, perm = Permissions.TrackingViewLive }, cancellationToken: ct))).ToHashSet();
        foreach (var (connectionId, conn) in due)
        {
            if (allowed.Contains(conn.EmployeeId)) { registry.MarkValidated(connectionId); continue; }
            registry.Remove(connectionId);
            await hub.Groups.RemoveFromGroupAsync(connectionId, "scope:all", ct);
            if (conn.Scope.DepartmentId is { } d) await hub.Groups.RemoveFromGroupAsync(connectionId, "scope:dept:" + d, ct);
            conn.Context.Abort();
            logger.LogInformation("Live map connection of employee {EmployeeId} closed: access no longer valid", conn.EmployeeId);
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        await RevalidateAsync(ct);
        if (!registry.Any) return;
        IReadOnlyList<LiveMarker> all;
        using (var scope = scopeFactory.CreateScope())
            all = await scope.ServiceProvider.GetRequiredService<LiveTrackingService>().LoadAsync(null, ct);

        var changed = new List<LiveMarker>();
        var seen = new HashSet<int>();
        foreach (var m in all)
        {
            seen.Add(m.EmployeeId);
            var key = m.ChangeKey;
            if (!_last.TryGetValue(m.EmployeeId, out var prev) || prev.Key != key) changed.Add(m);
            _last[m.EmployeeId] = (key, m);
        }
        var removed = _last.Keys.Where(id => !seen.Contains(id)).ToList();
        foreach (var id in removed) _last.Remove(id);
        if (changed.Count == 0 && removed.Count == 0) return;

        var stamp = DateTime.UtcNow;
        if (changed.Count > 0)
        {
            await hub.Clients.Group("scope:all").SendAsync("locations", changed, stamp, ct);
            foreach (var g in changed.Where(m => m.DepartmentId is not null).GroupBy(m => m.DepartmentId!.Value))
                await hub.Clients.Group("scope:dept:" + g.Key).SendAsync("locations", g.ToList(), stamp, ct);
        }
        if (removed.Count > 0)
        {
            await hub.Clients.Group("scope:all").SendAsync("removed", removed, ct);
        }

        foreach (var (connectionId, conn) in registry.Snapshot())
        {
            var scope = conn.Scope;
            if (scope.Kind is "all" or "dept") continue;
            var mine = changed.Where(m => scope.Allows(m.EmployeeId, m.DepartmentId)).ToList();
            if (mine.Count > 0) await hub.Clients.Client(connectionId).SendAsync("locations", mine, stamp, ct);
        }
    }
}
