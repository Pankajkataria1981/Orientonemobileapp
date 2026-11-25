using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class AlertsViewModel
{
    public AlertFilter Filter { get; init; } = new();
    public PagedList<AlertRow> Alerts { get; init; } = new();
    public PagedList<FuelAlertRow> FuelAlerts { get; init; } = new();
    public IReadOnlyList<string> RuleCodes { get; init; } = Array.Empty<string>();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
}

/// <summary>Fraud &amp; exception alerts. Wording throughout: these are flags for review, not proof of fraud.</summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.AlertView)]
public sealed class AlertsController(AlertRepository repo, AlertService service, LookupRepository lookups, IScopeResolver scopes, IOptions<MapOptions> map) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index([FromQuery] AlertFilter f, CancellationToken ct)
    {
        if (!Request.Query.ContainsKey("openOnly")) f.OpenOnly = f.Status is null;
        var scope = await scopes.GetAsync(ct);
        return View(new AlertsViewModel
        {
            Filter = f,
            Alerts = f.Tab == "fuel" ? new PagedList<AlertRow>() : await repo.AlertsAsync(f, scope, ct),
            FuelAlerts = f.Tab == "fuel" ? await repo.FuelAlertsAsync(f, scope, ct) : new PagedList<FuelAlertRow>(),
            RuleCodes = await repo.FuelRuleCodesAsync(ct),
            Departments = await lookups.DepartmentsAsync(ct: ct), Employees = await lookups.EmployeesAsync(f.DepartmentId, activeOnly: false, ct: ct)
        });
    }

    [HttpGet]
    public async Task<IActionResult> Details(long id, CancellationToken ct)
    {
        var a = await repo.AlertAsync(id, ct);
        if (a is null) return NotFound();
        if (!await AllowedAsync(a.EmployeeID, ct)) return Forbid();
        ViewData["Map"] = map.Value;
        return View(a);
    }

    [HttpPost]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.AlertManage)]
    public async Task<IActionResult> Update(long id, AlertStatus status, string? remarks, string? returnUrl, CancellationToken ct)
    {
        var a = await repo.AlertAsync(id, ct);
        if (a is null) return NotFound();
        if (!await AllowedAsync(a.EmployeeID, ct)) return Forbid();
        try { await service.UpdateAlertAsync(id, status, remarks, ct); TempData["Success"] = $"Alert {status.ToString().ToLowerInvariant()}."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return Url.IsLocalUrl(returnUrl) ? LocalRedirect(returnUrl!) : RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.FuelVerify)]
    public async Task<IActionResult> UpdateFuel(long id, AlertStatus status, string? remarks, string? returnUrl, CancellationToken ct)
    {
        var emp = await repo.FuelAlertEmployeeAsync(id, ct);
        if (emp is null) return NotFound();
        if (!await scopes.CanAccessEmployeeAsync(emp.Value, ct)) return Forbid();
        try { await service.UpdateFuelAlertAsync(id, status, remarks, ct); TempData["Success"] = $"Fuel alert {status.ToString().ToLowerInvariant()}."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return Url.IsLocalUrl(returnUrl) ? LocalRedirect(returnUrl!) : RedirectToAction(nameof(Index), new { tab = "fuel" });
    }

    private async Task<bool> AllowedAsync(int? employeeId, CancellationToken ct)
    {
        var scope = await scopes.GetAsync(ct);
        return scope.IsAll || (employeeId is not null && await scopes.CanAccessEmployeeAsync(employeeId.Value, ct));
    }
}
