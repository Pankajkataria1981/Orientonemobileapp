using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class RouteQuery
{
    public int? EmployeeId { get; set; }
    public int? DepartmentId { get; set; }
    public DateTime? Date { get; set; }
    public string? FromTime { get; set; }
    public string? ToTime { get; set; }
    public Guid? DutySessionId { get; set; }
}

public sealed class RouteViewModel
{
    public RouteQuery Query { get; init; } = new();
    public EmployeeBrief? Employee { get; init; }
    public RouteResult? Result { get; init; }
    public DateTime FromUtc { get; init; }
    public DateTime ToUtc { get; init; }
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
    public MapOptions Map { get; init; } = new();
    public string? Error { get; init; }
}

/// <summary>Route history with gaps, stops, events, playback and export. Every view is written to AppDataAccessLog.</summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.TrackingViewHistory)]
public sealed class EmployeeRouteHistoryController(
    RouteService routes, TrackingRepository tracking, LookupRepository lookups, IScopeResolver scopes,
    DataAccessLogger accessLog, ExportService export, PortalTime time, IOptions<MapOptions> map) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index([FromQuery] RouteQuery q, CancellationToken ct)
    {
        q.Date ??= time.Today;
        var vm = await BuildAsync(q, ct);
        if (vm is null) return Forbid();
        return View(vm);
    }

    [HttpGet]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.ReportExport)]
    public async Task<IActionResult> Export([FromQuery] RouteQuery q, string format, CancellationToken ct)
    {
        if (!ExportService.TryParse(format, out var fmt) || q.EmployeeId is null) return BadRequest();
        q.Date ??= time.Today;
        var vm = await BuildAsync(q, ct, logView: false);
        if (vm?.Result is null || vm.Employee is null) return Forbid();
        var window = $"{time.Format(vm.FromUtc)} → {time.Format(vm.ToUtc)}";
        var table = RouteService.ToTable(vm.Result, vm.Employee, time, window);
        var file = await export.ExportAsync(table, fmt, "route-" + vm.Employee.EmployeeCode, vm.Employee.EmployeeID, window, ct);
        return File(file.Content, file.ContentType, file.FileName);
    }

    private async Task<RouteViewModel?> BuildAsync(RouteQuery q, CancellationToken ct, bool logView = true)
    {
        var day = q.Date!.Value.Date;
        var from = day + (TimeSpan.TryParse(q.FromTime, out var ft) ? ft : TimeSpan.Zero);
        var to = day + (TimeSpan.TryParse(q.ToTime, out var tt) && tt > TimeSpan.Zero ? tt : TimeSpan.FromDays(1));
        if (to <= from) to = from.AddHours(1);
        var fromUtc = time.ToUtc(from);
        var toUtc = time.ToUtc(to);

        EmployeeBrief? emp = null;
        RouteResult? result = null;
        if (q.EmployeeId is not null)
        {
            if (!await scopes.CanAccessEmployeeAsync(q.EmployeeId.Value, ct)) return null;
            emp = await tracking.EmployeeAsync(q.EmployeeId.Value, ct);
            if (emp is not null)
            {
                result = await routes.BuildAsync(emp.EmployeeID, fromUtc, toUtc, q.DutySessionId, ct);
                if (logView)
                    await accessLog.LogAsync("RouteHistory", emp.EmployeeID, "AppEmployeeGPSLog", emp.EmployeeID.ToString(),
                        $"{from:yyyy-MM-dd HH:mm} → {to:yyyy-MM-dd HH:mm} local; points={result.Route.Points.Count}", ct);
            }
        }
        return new RouteViewModel
        {
            Query = q, Employee = emp, Result = result, FromUtc = fromUtc, ToUtc = toUtc,
            Departments = await lookups.DepartmentsAsync(ct: ct),
            Employees = await lookups.EmployeesAsync(q.DepartmentId, activeOnly: false, ct: ct),
            Map = map.Value
        };
    }
}
