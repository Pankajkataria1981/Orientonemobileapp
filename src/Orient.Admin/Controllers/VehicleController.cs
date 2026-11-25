using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class VehicleIndexViewModel
{
    public PagedList<VehicleForm> Rows { get; init; } = new();
    public string? Search { get; init; }
    public bool IncludeInactive { get; init; }
}

public sealed class VehicleEditViewModel
{
    public VehicleForm Form { get; init; } = new();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<VehicleAssignmentRow> Assignments { get; init; } = Array.Empty<VehicleAssignmentRow>();
    public IReadOnlyList<OdometerRow> Odometer { get; init; } = Array.Empty<OdometerRow>();
}

[Authorize(Policy = Permissions.PolicyPrefix + Permissions.VehicleManage)]
public sealed class VehicleController(VehicleRepository repo, VehicleService service, LookupRepository lookups, IScopeResolver scopes, PortalTime time) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(string? search, bool includeInactive, [FromQuery] ListQuery q, CancellationToken ct) =>
        View(new VehicleIndexViewModel { Rows = await repo.ListAsync(search, includeInactive, q, ct), Search = search, IncludeInactive = includeInactive });

    [HttpGet]
    public async Task<IActionResult> Edit(int? id, CancellationToken ct)
    {
        var form = id is null ? new VehicleForm() : await repo.GetAsync(id.Value, ct);
        if (form is null) return NotFound();
        return View(await ModelAsync(form, ct));
    }

    [HttpPost]
    public async Task<IActionResult> Save(VehicleForm form, CancellationToken ct)
    {
        if (ModelState.IsValid)
        {
            try
            {
                var id = await service.SaveAsync(form, ct);
                TempData["Success"] = "Vehicle saved.";
                return RedirectToAction(nameof(Edit), new { id });
            }
            catch (ReviewException ex) { ModelState.AddModelError("", ex.Message); }
        }
        return View("Edit", await ModelAsync(form, ct));
    }

    [HttpPost]
    public async Task<IActionResult> Assign(int vehicleId, int employeeId, DateTime fromDate, DateTime? toDate, bool isPrimary, CancellationToken ct)
    {
        if (!await scopes.CanAccessEmployeeAsync(employeeId, ct)) return Forbid();
        try { await service.AssignAsync(vehicleId, employeeId, fromDate, toDate, isPrimary, ct); TempData["Success"] = "Vehicle assigned."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Edit), new { id = vehicleId });
    }

    [HttpPost]
    public async Task<IActionResult> EndAssignment(int vehicleId, int assignmentId, DateTime? toDate, CancellationToken ct)
    {
        try { await service.EndAssignmentAsync(assignmentId, toDate ?? time.Today, ct); TempData["Success"] = "Assignment ended."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Edit), new { id = vehicleId });
    }

    private async Task<VehicleEditViewModel> ModelAsync(VehicleForm form, CancellationToken ct) => new()
    {
        Form = form, Departments = await lookups.DepartmentsAsync(ct: ct), Employees = await lookups.EmployeesAsync(ct: ct),
        Assignments = form.VehicleID is null ? Array.Empty<VehicleAssignmentRow>() : await repo.AssignmentsAsync(form.VehicleID.Value, ct),
        Odometer = form.VehicleID is null ? Array.Empty<OdometerRow>() : await repo.OdometerAsync(form.VehicleID.Value, await scopes.GetAsync(ct), 100, ct)
    };
}
