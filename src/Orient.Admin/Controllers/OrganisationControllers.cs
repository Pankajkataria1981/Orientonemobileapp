using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class DepartmentEditViewModel
{
    public DepartmentForm Form { get; init; } = new();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
}

[Authorize(Policy = Permissions.PolicyPrefix + Permissions.EmployeeManage)]
public sealed class DepartmentController(OrganisationRepository repo, OrganisationService service, LookupRepository lookups) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct) => View(await repo.DepartmentsAsync(ct));

    [HttpGet]
    public async Task<IActionResult> Edit(int? id, CancellationToken ct)
    {
        var form = id is null ? new DepartmentForm() : await repo.DepartmentAsync(id.Value, ct);
        return form is null ? NotFound() : View(await ModelAsync(form, ct));
    }

    [HttpPost]
    public async Task<IActionResult> Save(DepartmentForm form, CancellationToken ct)
    {
        if (ModelState.IsValid)
        {
            try { await service.SaveDepartmentAsync(form, ct); TempData["Success"] = $"Department {form.DepartmentCode} saved."; return RedirectToAction(nameof(Index)); }
            catch (ReviewException ex) { ModelState.AddModelError("", ex.Message); }
        }
        return View("Edit", await ModelAsync(form, ct));
    }

    private async Task<DepartmentEditViewModel> ModelAsync(DepartmentForm f, CancellationToken ct) => new()
    {
        Form = f, Departments = (await lookups.DepartmentsAsync(ct: ct)).Where(d => d.Value != f.DepartmentID?.ToString()).ToList(),
        Employees = await lookups.EmployeesAsync(ct: ct)
    };
}

public sealed class LocationEditViewModel
{
    public LocationForm Form { get; init; } = new();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public MapOptions Map { get; init; } = new();
}

/// <summary>Reporting location (geofence) master with map picker for latitude / longitude / radius.</summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.EmployeeManage)]
public sealed class ReportingLocationController(OrganisationRepository repo, OrganisationService service, LookupRepository lookups, IOptions<MapOptions> map) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(bool includeInactive, CancellationToken ct)
    {
        ViewData["IncludeInactive"] = includeInactive;
        return View(await repo.LocationsAsync(includeInactive, ct));
    }

    [HttpGet]
    public async Task<IActionResult> Edit(int? id, CancellationToken ct)
    {
        var form = id is null ? new LocationForm() : await repo.LocationAsync(id.Value, ct);
        return form is null ? NotFound() : View(await ModelAsync(form, ct));
    }

    [HttpPost]
    public async Task<IActionResult> Save(LocationForm form, CancellationToken ct)
    {
        if (ModelState.IsValid)
        {
            try { await service.SaveLocationAsync(form, ct); TempData["Success"] = $"Reporting location {form.LocationCode} saved."; return RedirectToAction(nameof(Index)); }
            catch (ReviewException ex) { ModelState.AddModelError("", ex.Message); }
        }
        return View("Edit", await ModelAsync(form, ct));
    }

    private async Task<LocationEditViewModel> ModelAsync(LocationForm f, CancellationToken ct) => new()
    {
        Form = f, Departments = await lookups.DepartmentsAsync(ct: ct), Map = map.Value
    };
}

public sealed class DeviceIndexViewModel
{
    public PagedList<DeviceRow> Rows { get; init; } = new();
    public int? EmployeeId { get; init; }
    public byte? Status { get; init; }
    public string? Search { get; init; }
}

/// <summary>Device approval, revocation (+ refresh-token revocation) and heartbeat diagnostics.</summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.DeviceManage)]
public sealed class DeviceController(EmployeeRepository repo, OrganisationService service, IScopeResolver scopes) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(int? employeeId, byte? status, string? search, [FromQuery] ListQuery q, CancellationToken ct) =>
        View(new DeviceIndexViewModel
        {
            Rows = await repo.DevicesAsync(employeeId, status, search, await scopes.GetAsync(ct), q, ct), EmployeeId = employeeId, Status = status, Search = search
        });

    [HttpGet]
    public async Task<IActionResult> Details(Guid id, CancellationToken ct)
    {
        var d = await repo.DeviceAsync(id, ct);
        if (d is null) return NotFound();
        if (!await scopes.CanAccessEmployeeAsync(d.EmployeeID, ct)) return Forbid();
        return View(d);
    }

    [HttpPost]
    public async Task<IActionResult> Approve(Guid id, CancellationToken ct)
    {
        var d = await repo.DeviceAsync(id, ct);
        if (d is null) return NotFound();
        if (!await scopes.CanAccessEmployeeAsync(d.EmployeeID, ct)) return Forbid();
        try { await service.ApproveDeviceAsync(id, ct); TempData["Success"] = "Device approved."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    public async Task<IActionResult> Revoke(Guid id, bool block, string reason, CancellationToken ct)
    {
        var d = await repo.DeviceAsync(id, ct);
        if (d is null) return NotFound();
        if (!await scopes.CanAccessEmployeeAsync(d.EmployeeID, ct)) return Forbid();
        try { await service.RevokeDeviceAsync(id, block, reason, ct); TempData["Success"] = block ? "Device blocked and its tokens revoked." : "Device revoked and its tokens revoked."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Details), new { id });
    }
}

/// <summary>Forgot-password requests from the app: complete (issue temporary password) or reject.</summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.EmployeeManage)]
public sealed class PasswordResetController(EmployeeRepository repo, EmployeeService service, IScopeResolver scopes) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(byte? status, [FromQuery] ListQuery q, CancellationToken ct)
    {
        ViewData["Status"] = status;
        return View(await repo.ResetRequestsAsync(status, await scopes.GetAsync(ct), q, ct));
    }

    [HttpPost]
    public async Task<IActionResult> Complete(long id, string reason, CancellationToken ct)
    {
        var employeeId = await repo.ResetRequestEmployeeAsync(id, ct) ?? 0;
        if (employeeId == 0) { TempData["Error"] = "The request does not match a known employee; reject it instead."; return RedirectToAction(nameof(Index)); }
        if (!await scopes.CanAccessEmployeeAsync(employeeId, ct)) return Forbid();
        try { return View("~/Views/Employee/PasswordIssued.cshtml", await service.ResetPasswordAsync(employeeId, reason, id, ct)); }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; return RedirectToAction(nameof(Index)); }
    }

    [HttpPost]
    public async Task<IActionResult> Reject(long id, string remarks, CancellationToken ct)
    {
        var emp = await repo.ResetRequestEmployeeAsync(id, ct);
        var scope = await scopes.GetAsync(ct);
        if (emp is null ? !scope.IsAll : !await scopes.CanAccessEmployeeAsync(emp.Value, ct)) return Forbid();
        try { await service.RejectResetRequestAsync(id, remarks, ct); TempData["Success"] = "Request rejected."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Index));
    }
}
