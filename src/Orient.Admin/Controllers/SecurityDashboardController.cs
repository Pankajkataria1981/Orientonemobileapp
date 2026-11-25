using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Services;
using Orient.Application.Common;
using Orient.Contracts;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class SecurityDashboardViewModel
{
    public SecurityFilter Filter { get; init; } = new();
    public DateTime FromLocal { get; init; }
    public DateTime ToLocal { get; init; }
    public SecurityKpis Kpis { get; init; } = new();
    public IReadOnlyList<SecurityTimelineRow> Events { get; init; } = Array.Empty<SecurityTimelineRow>();
    public IReadOnlyList<SecurityAlertDto> Alerts { get; init; } = Array.Empty<SecurityAlertDto>();
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public ChainVerifyResult? Chain { get; init; }
}

public sealed class SecurityInvestigationViewModel
{
    public int EmployeeId { get; init; }
    public string EmployeeName { get; init; } = "";
    public SecurityFilter Filter { get; init; } = new();
    public DateTime FromLocal { get; init; }
    public DateTime ToLocal { get; init; }
    public SecurityKpis Kpis { get; init; } = new();
    public IReadOnlyList<SecurityTimelineRow> Timeline { get; init; } = Array.Empty<SecurityTimelineRow>();
    public IReadOnlyList<SecurityAlertDto> Alerts { get; init; } = Array.Empty<SecurityAlertDto>();
}

/// <summary>Security audit dashboard + investigation view (security.alerts). Every view is audited (AppAuditEvent).</summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.SecurityAlerts)]
public sealed class SecurityDashboardController(SecurityDashboardService service, LookupRepository lookups) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index([FromQuery] SecurityFilter f, CancellationToken ct) => View(await BuildAsync(f, null, ct));

    [HttpGet]
    public async Task<IActionResult> Investigate(int employeeId, [FromQuery] SecurityFilter f, CancellationToken ct)
    {
        if (!await service.CanSeeAsync(employeeId, ct)) return NotFound();
        f.EmployeeId = employeeId;
        var (fromLocal, toLocal, fu, tu) = service.Period(f, 3);
        await service.AuditViewAsync("SecurityInvestigationViewed", employeeId, f, fu, tu, ct);
        var timeline = await service.TimelineAsync(f, fu, tu, 2000, ct);
        var name = (await lookups.EmployeesAsync(activeOnly: false, ct: ct)).FirstOrDefault(e => e.Value == employeeId.ToString())?.Text ?? employeeId.ToString();
        return View(new SecurityInvestigationViewModel
        {
            EmployeeId = employeeId, EmployeeName = name, Filter = f, FromLocal = fromLocal, ToLocal = toLocal,
            Kpis = await service.KpisAsync(f, fu, tu, ct), Timeline = timeline, Alerts = await service.AlertsAsync(employeeId, ct)
        });
    }

    [HttpPost]
    public async Task<IActionResult> ResolveAlert(long alertId, AlertStatus toStatus, string? remarks, int? employeeId, CancellationToken ct)
    {
        try { await service.ResolveAsync(alertId, toStatus, remarks, ct); TempData["Success"] = $"Alert {alertId}: {Labels.AlertStatus((byte)toStatus)}."; }
        catch (OrientApiException ex) { TempData["Error"] = ex.Describe(); }
        return employeeId is null ? RedirectToAction(nameof(Index)) : RedirectToAction(nameof(Investigate), new { employeeId });
    }

    [HttpPost]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.AuditView)]
    public async Task<IActionResult> VerifyChain(CancellationToken ct)
    {
        try { return View("Index", await BuildAsync(new SecurityFilter(), await service.VerifyChainAsync(ct), ct)); }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; return RedirectToAction(nameof(Index)); }
    }

    private async Task<SecurityDashboardViewModel> BuildAsync(SecurityFilter f, ChainVerifyResult? chain, CancellationToken ct)
    {
        var (fromLocal, toLocal, fu, tu) = service.Period(f);
        await service.AuditViewAsync("SecurityDashboardViewed", null, f, fu, tu, ct);
        return new SecurityDashboardViewModel
        {
            Filter = f, FromLocal = fromLocal, ToLocal = toLocal, Chain = chain,
            Kpis = await service.KpisAsync(f, fu, tu, ct), Events = await service.TimelineAsync(f, fu, tu, 300, ct),
            Alerts = await service.AlertsAsync(f.EmployeeId, ct),
            Employees = await lookups.EmployeesAsync(f.DepartmentId, false, ct), Departments = await lookups.DepartmentsAsync(ct: ct)
        };
    }
}
