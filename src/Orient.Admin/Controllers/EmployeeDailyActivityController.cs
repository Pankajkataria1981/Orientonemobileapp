using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class DailyActivityViewModel
{
    public int? EmployeeId { get; init; }
    public int? DepartmentId { get; init; }
    public DateTime Date { get; init; }
    public EmployeeBrief? Employee { get; init; }
    public IReadOnlyList<TimelineRow> Timeline { get; init; } = Array.Empty<TimelineRow>();
    public RouteResult? Route { get; init; }
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
    public MapOptions Map { get; init; } = new();
}

/// <summary>Chronological day timeline (AppActivityTimeline) side by side with the day's route.</summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.TrackingViewHistory)]
public sealed class EmployeeDailyActivityController(
    ActivityRepository activity, TrackingRepository tracking, RouteService routes, LookupRepository lookups,
    IScopeResolver scopes, DataAccessLogger accessLog, PortalTime time, IOptions<MapOptions> map) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(int? employeeId, int? departmentId, DateTime? date, CancellationToken ct)
    {
        var day = (date ?? time.Today).Date;
        EmployeeBrief? emp = null;
        IReadOnlyList<TimelineRow> timeline = Array.Empty<TimelineRow>();
        RouteResult? route = null;
        if (employeeId is not null)
        {
            if (!await scopes.CanAccessEmployeeAsync(employeeId.Value, ct)) return Forbid();
            emp = await tracking.EmployeeAsync(employeeId.Value, ct);
            if (emp is null) return NotFound();
            timeline = await activity.TimelineAsync(emp.EmployeeID, day, ct);
            var (fromUtc, toUtc) = time.DayRangeUtc(day, day);
            route = await routes.BuildAsync(emp.EmployeeID, fromUtc, toUtc, null, ct);
            await accessLog.LogAsync("DailyActivity", emp.EmployeeID, "AppActivityTimeline", emp.EmployeeID.ToString(),
                $"date={day:yyyy-MM-dd}; events={timeline.Count}; points={route.Route.Points.Count}", ct);
        }
        return View(new DailyActivityViewModel
        {
            EmployeeId = employeeId, DepartmentId = departmentId, Date = day, Employee = emp, Timeline = timeline, Route = route,
            Departments = await lookups.DepartmentsAsync(ct: ct), Employees = await lookups.EmployeesAsync(departmentId, activeOnly: false, ct: ct),
            Map = map.Value
        });
    }
}
