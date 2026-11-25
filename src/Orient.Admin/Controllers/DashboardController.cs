using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class DashboardViewModel
{
    public DashboardFilter Filter { get; init; } = new();
    public KpiRow Kpis { get; init; } = new();
    public IReadOnlyList<AlertBrief> Alerts { get; init; } = Array.Empty<AlertBrief>();
    public IReadOnlyList<TrendPoint> Trend { get; init; } = Array.Empty<TrendPoint>();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Locations { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Vehicles { get; init; } = Array.Empty<SelectItem>();
}

[Authorize(Policy = Permissions.PolicyPrefix + Permissions.ReportView)]
public sealed class DashboardController(DashboardRepository repo, LookupRepository lookups, IScopeResolver scopes, PortalTime time) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(DateTime? date, int? departmentId, int? employeeId, int? locationId, int? vehicleId, CancellationToken ct)
    {
        var scope = await scopes.GetAsync(ct);
        if (employeeId is not null && !await scopes.CanAccessEmployeeAsync(employeeId.Value, ct)) return Forbid();
        var filter = new DashboardFilter
        {
            Date = (date ?? time.Today).Date, DepartmentId = departmentId, EmployeeId = employeeId, LocationId = locationId, VehicleId = vehicleId
        };
        var vm = new DashboardViewModel
        {
            Filter = filter,
            Kpis = await repo.KpisAsync(filter, scope, ct),
            Alerts = HttpContext.RequestServices.GetRequiredService<ICurrentUser>().Has(Permissions.AlertView) ? await repo.OpenAlertsAsync(scope, departmentId, 10, ct) : Array.Empty<AlertBrief>(),
            Trend = await repo.TrendAsync(scope, filter.Date, 7, departmentId, ct),
            Departments = await lookups.DepartmentsAsync(ct: ct),
            Employees = await lookups.EmployeesAsync(departmentId, ct: ct),
            Locations = await lookups.ReportingLocationsAsync(ct),
            Vehicles = await lookups.VehiclesAsync(ct)
        };
        return View(vm);
    }
}
