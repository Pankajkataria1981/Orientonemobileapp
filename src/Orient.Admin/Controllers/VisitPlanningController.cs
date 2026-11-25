using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class PlanningIndexViewModel
{
    public AssignmentFilter Filter { get; init; } = new();
    public PagedList<AssignmentRow> Rows { get; init; } = new();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
}

public sealed class AssignmentEditViewModel
{
    public AssignmentForm Form { get; init; } = new();
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Types { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Purposes { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Parties { get; init; } = Array.Empty<SelectItem>();
    public MapOptions Map { get; init; } = new();
}

/// <summary>Visit planning: assignments for employees in the planner's scope.</summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.VisitPlan)]
public sealed class VisitPlanningController(
    VisitPlanningRepository repo, VisitPlanningService service, LookupRepository lookups, IScopeResolver scopes, PortalTime time,
    IOptions<MapOptions> map) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index([FromQuery] AssignmentFilter f, CancellationToken ct)
    {
        if (f.From is null && f.To is null) { f.From = time.Today.AddDays(-7); f.To = time.Today.AddDays(30); }
        var scope = await scopes.GetAsync(ct);
        return View(new PlanningIndexViewModel
        {
            Filter = f, Rows = await repo.ListAsync(f, scope, ct),
            Departments = await lookups.DepartmentsAsync(ct: ct), Employees = await lookups.EmployeesAsync(f.DepartmentId, ct: ct)
        });
    }

    [HttpGet]
    public async Task<IActionResult> Create(int? employeeId, CancellationToken ct) =>
        View("Edit", await EditModelAsync(new AssignmentForm { AssignedEmployeeId = employeeId, PlannedDate = time.Today }, ct));

    [HttpGet]
    public async Task<IActionResult> Edit(Guid id, CancellationToken ct)
    {
        var form = await repo.GetFormAsync(id, ct);
        if (form is null) return NotFound();
        if (!await scopes.CanAccessEmployeeAsync(form.AssignedEmployeeId!.Value, ct)) return Forbid();
        return View(await EditModelAsync(form, ct));
    }

    [HttpPost]
    public async Task<IActionResult> Save(AssignmentForm form, CancellationToken ct)
    {
        if (form.AssignedEmployeeId is not null && !await scopes.CanAccessEmployeeAsync(form.AssignedEmployeeId.Value, ct))
            ModelState.AddModelError(nameof(form.AssignedEmployeeId), "This employee is outside your data scope.");
        if (form.AssignmentId is not null)
        {
            var existing = await repo.GetFormAsync(form.AssignmentId.Value, ct);
            if (existing is null) return NotFound();
            if (!await scopes.CanAccessEmployeeAsync(existing.AssignedEmployeeId!.Value, ct)) return Forbid();
        }
        if (!ModelState.IsValid) return View("Edit", await EditModelAsync(form, ct));
        try
        {
            var id = await service.SaveAsync(form, ct);
            TempData["Success"] = form.AssignmentId is null ? "Visit assignment created." : "Visit assignment updated.";
            return RedirectToAction(nameof(Index), new { employeeId = form.AssignedEmployeeId, from = form.PlannedDate?.ToString("yyyy-MM-dd"), to = form.PlannedDate?.ToString("yyyy-MM-dd") });
        }
        catch (ReviewException ex)
        {
            ModelState.AddModelError("", ex.Message);
            return View("Edit", await EditModelAsync(form, ct));
        }
    }

    [HttpPost]
    public async Task<IActionResult> Reschedule(Guid id, DateTime newDate, string? newTime, string reason, CancellationToken ct)
    {
        if (!await CanTouchAsync(id, ct)) return Forbid();
        try { await service.RescheduleAsync(id, newDate, newTime, reason, ct); TempData["Success"] = "Assignment rescheduled (a new pending assignment was created)."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    public async Task<IActionResult> Cancel(Guid id, string reason, CancellationToken ct)
    {
        if (!await CanTouchAsync(id, ct)) return Forbid();
        try { await service.CancelAsync(id, reason, ct); TempData["Success"] = "Assignment cancelled."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Index));
    }

    private async Task<bool> CanTouchAsync(Guid id, CancellationToken ct)
    {
        var form = await repo.GetFormAsync(id, ct);
        return form is not null && await scopes.CanAccessEmployeeAsync(form.AssignedEmployeeId!.Value, ct);
    }

    private async Task<AssignmentEditViewModel> EditModelAsync(AssignmentForm form, CancellationToken ct) => new()
    {
        Form = form, Employees = await lookups.EmployeesAsync(ct: ct), Types = await lookups.VisitTypesAsync(ct),
        Purposes = await lookups.VisitPurposesAsync(ct), Parties = await lookups.PartiesAsync(ct), Map = map.Value
    };
}
