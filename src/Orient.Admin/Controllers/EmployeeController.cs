using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class EmployeeIndexViewModel
{
    public EmployeeFilter Filter { get; init; } = new();
    public PagedList<EmployeeListRow> Rows { get; init; } = new();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
}

public sealed class EmployeeEditViewModel
{
    public EmployeeForm Form { get; init; } = new();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Managers { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Roles { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Locations { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<DeviceRow> Devices { get; init; } = Array.Empty<DeviceRow>();
    public (DateTime? LastLoginUtc, DateTime? LockoutEndUtc, bool MustChange, DateTime? PasswordChangedUtc, int FailedCount)? Credential { get; init; }
    public bool CanAssignRoles { get; init; }
    public bool CanManage { get; init; }
}

[Authorize(Policy = Permissions.PolicyPrefix + Permissions.EmployeeView)]
public sealed class EmployeeController(
    EmployeeRepository repo, EmployeeService service, LookupRepository lookups, IScopeResolver scopes, ICurrentUser me) : Controller
{
    private bool CanAssignRoles => me.Has(Permissions.RoleManage);

    [HttpGet]
    public async Task<IActionResult> Index([FromQuery] EmployeeFilter f, CancellationToken ct) =>
        View(new EmployeeIndexViewModel { Filter = f, Rows = await repo.ListAsync(f, await scopes.GetAsync(ct), ct), Departments = await lookups.DepartmentsAsync(false, ct) });

    [HttpGet]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.EmployeeManage)]
    public async Task<IActionResult> Create(CancellationToken ct) =>
        View("Edit", await ModelAsync(new EmployeeForm { DepartmentID = me.DataScope == "dept" ? me.DepartmentId : null, Categories = new() { 1 } }, ct));

    [HttpPost]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.EmployeeManage)]
    public async Task<IActionResult> Create(EmployeeForm form, CancellationToken ct)
    {
        form.EmployeeID = null;
        if (!ModelState.IsValid) return View("Edit", await ModelAsync(form, ct));
        try
        {
            var issued = await service.CreateAsync(form, CanAssignRoles, ct);
            // Rendered directly (never stored in TempData/cookies): the temporary password is shown exactly once.
            return View("PasswordIssued", issued);
        }
        catch (ReviewException ex)
        {
            ModelState.AddModelError("", ex.Message);
            return View("Edit", await ModelAsync(form, ct));
        }
    }

    [HttpGet]
    public async Task<IActionResult> Edit(int id, CancellationToken ct)
    {
        if (!await scopes.CanAccessEmployeeAsync(id, ct)) return Forbid();
        var form = await repo.GetFormAsync(id, ct);
        if (form is null) return NotFound();
        return View(await ModelAsync(form, ct));
    }

    [HttpPost]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.EmployeeManage)]
    public async Task<IActionResult> Edit(int id, EmployeeForm form, CancellationToken ct)
    {
        if (!await scopes.CanAccessEmployeeAsync(id, ct)) return Forbid();
        form.EmployeeID = id;
        if (ModelState.IsValid)
        {
            try
            {
                await service.UpdateAsync(form, CanAssignRoles, ct);
                TempData["Success"] = "Employee saved.";
                return RedirectToAction(nameof(Edit), new { id });
            }
            catch (ReviewException ex) { ModelState.AddModelError("", ex.Message); }
        }
        return View(await ModelAsync(form, ct));
    }

    [HttpPost]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.EmployeeManage)]
    public async Task<IActionResult> SetActive(int id, bool active, string reason, CancellationToken ct)
    {
        if (!await scopes.CanAccessEmployeeAsync(id, ct)) return Forbid();
        try { await service.SetActiveAsync(id, active, reason, ct); TempData["Success"] = active ? "Employee reactivated." : "Employee deactivated; sessions and refresh tokens revoked."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Edit), new { id });
    }

    [HttpPost]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.EmployeeManage)]
    public async Task<IActionResult> ResetPassword(int id, string reason, CancellationToken ct)
    {
        if (!await scopes.CanAccessEmployeeAsync(id, ct)) return Forbid();
        try { return View("PasswordIssued", await service.ResetPasswordAsync(id, reason, null, ct)); }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; return RedirectToAction(nameof(Edit), new { id }); }
    }

    private async Task<EmployeeEditViewModel> ModelAsync(EmployeeForm form, CancellationToken ct) => new()
    {
        Form = form,
        Departments = await lookups.DepartmentsAsync(ct: ct),
        Managers = (await lookups.EmployeesAsync(ct: ct)).Where(e => e.Value != form.EmployeeID?.ToString()).ToList(),
        Roles = await lookups.RolesAsync(ct),
        Locations = await lookups.ReportingLocationsAsync(ct),
        Devices = form.EmployeeID is null ? Array.Empty<DeviceRow>()
            : (await repo.DevicesAsync(form.EmployeeID, null, null, await scopes.GetAsync(ct), new ListQuery { PageSize = 50 }, ct)).Items,
        Credential = form.EmployeeID is null ? null : await repo.CredentialInfoAsync(form.EmployeeID.Value, ct),
        CanAssignRoles = CanAssignRoles,
        CanManage = me.Has(Permissions.EmployeeManage)
    };
}
