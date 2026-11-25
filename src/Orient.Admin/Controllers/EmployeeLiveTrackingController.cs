using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class LiveTrackingViewModel
{
    public IReadOnlyList<LiveMarker> Markers { get; init; } = Array.Empty<LiveMarker>();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public MapOptions Map { get; init; } = new();
    public int PushIntervalSeconds { get; init; }
}

/// <summary>Live map of all employees the viewer may see. Updates via SignalR (/hubs/tracking) with JSON polling fallback.</summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.TrackingViewLive)]
public sealed class EmployeeLiveTrackingController(
    LiveTrackingService live, IScopeResolver scopes, LookupRepository lookups, DataAccessLogger accessLog,
    IOptions<MapOptions> map, IOptions<TrackingPushOptions> push) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var scope = await scopes.GetAsync(ct);
        var markers = await live.LoadAsync(scope, ct);
        await accessLog.LogAsync("LiveLocation", null, "LiveMap", null,
            $"Live map opened; scope={scope.Kind}; employees in view={markers.Count}", ct);
        return View(new LiveTrackingViewModel
        {
            Markers = markers, Departments = await lookups.DepartmentsAsync(ct: ct), Map = map.Value,
            PushIntervalSeconds = push.Value.PushIntervalSeconds
        });
    }

    /// <summary>Polling fallback (used when WebSockets/SignalR are unavailable).</summary>
    [HttpGet]
    public async Task<IActionResult> Data(CancellationToken ct)
    {
        var scope = await scopes.GetAsync(ct);
        return Json(new { generatedUtc = DateTime.UtcNow, items = await live.LoadAsync(scope, ct) });
    }
}
