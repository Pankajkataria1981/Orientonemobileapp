using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Services;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class LeaveMastersViewModel
{
    public string Tab { get; init; } = "types";
    public int Year { get; init; }
    public IReadOnlyList<LeaveTypeForm> Types { get; init; } = Array.Empty<LeaveTypeForm>();
    public IReadOnlyList<LeavePurposeForm> Purposes { get; init; } = Array.Empty<LeavePurposeForm>();
    public IReadOnlyList<LeavePolicyForm> Policies { get; init; } = Array.Empty<LeavePolicyForm>();
    public IReadOnlyList<HolidayForm> Holidays { get; init; } = Array.Empty<HolidayForm>();
    public IReadOnlyList<EligibilityRow> Eligibility { get; init; } = Array.Empty<EligibilityRow>();
    public IReadOnlyList<HierarchyRow> Hierarchy { get; init; } = Array.Empty<HierarchyRow>();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Units { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> AllActiveEmployees { get; init; } = Array.Empty<SelectItem>();
}

public sealed class LeaveBalancesViewModel
{
    public int Year { get; init; }
    public int? DepartmentId { get; init; }
    public int? EmployeeId { get; init; }
    public PagedList<BalanceRow> Rows { get; init; } = new();
    public IReadOnlyList<LedgerRow>? Ledger { get; init; }
    public IReadOnlyList<BalanceImportLine>? ImportResult { get; init; }
    public IReadOnlyList<SelectItem> TrackedTypes { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
}

/// <summary>Leave masters, approval hierarchy, eligibility and balances (leave.admin). All changes audited.</summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.LeaveAdmin)]
public sealed class LeaveMastersController(LeaveAdminService service, LookupRepository lookups, Db db, PortalTime time) : Controller
{
    public const long MaxCsvBytes = 2 * 1024 * 1024;

    [HttpGet]
    public async Task<IActionResult> Index(string? tab, int? year, CancellationToken ct)
    {
        tab = tab is "purposes" or "policies" or "holidays" or "eligibility" or "hierarchy" ? tab : "types";
        var y = year ?? time.Today.Year;
        using var cn = await db.OpenAsync(ct);
        var units = (await Dapper.SqlMapper.QueryAsync<(int Id, string Name)>(cn, new Dapper.CommandDefinition(
            "SELECT UnitID, UnitName FROM dbo.AppUnit WHERE IsActive = 1 ORDER BY UnitName", cancellationToken: ct))).Select(u => new SelectItem(u.Id.ToString(), u.Name)).ToList();
        var allActive = (await Dapper.SqlMapper.QueryAsync<(int Id, string Code, string Name)>(cn, new Dapper.CommandDefinition(
            "SELECT EmployeeID, EmployeeCode, FullName FROM dbo.AppEmployee WHERE IsActive = 1 ORDER BY FullName", cancellationToken: ct)))
            .Select(e => new SelectItem(e.Id.ToString(), $"{e.Name} ({e.Code})")).ToList();
        return View(new LeaveMastersViewModel
        {
            Tab = tab, Year = y,
            Types = await service.TypesAsync(ct), Purposes = await service.PurposesAsync(ct),
            Policies = tab == "policies" ? await service.PoliciesAsync(ct) : Array.Empty<LeavePolicyForm>(),
            Holidays = tab == "holidays" ? await service.HolidaysAsync(y, ct) : Array.Empty<HolidayForm>(),
            Eligibility = tab == "eligibility" ? await service.EligibilityAsync(ct) : Array.Empty<EligibilityRow>(),
            Hierarchy = tab == "hierarchy" ? await service.HierarchyAsync(ct) : Array.Empty<HierarchyRow>(),
            Departments = await lookups.DepartmentsAsync(ct: ct), Units = units,
            Employees = tab is "eligibility" or "hierarchy" ? await lookups.EmployeesAsync(ct: ct) : Array.Empty<SelectItem>(),
            AllActiveEmployees = tab == "hierarchy" ? allActive : Array.Empty<SelectItem>()
        });
    }

    [HttpPost]
    public Task<IActionResult> SaveType(LeaveTypeForm form, CancellationToken ct) => Run(() => service.SaveTypeAsync(form, ct), "types", $"Leave type {form.LeaveTypeCode} saved.");

    [HttpPost]
    public Task<IActionResult> SavePurpose(LeavePurposeForm form, CancellationToken ct) => Run(() => service.SavePurposeAsync(form, ct), "purposes", $"Purpose {form.PurposeCode} saved.");

    [HttpPost]
    public Task<IActionResult> SavePolicy(LeavePolicyForm form, CancellationToken ct) => Run(() => service.SavePolicyAsync(form, ct), "policies", "Policy saved.");

    [HttpPost]
    public Task<IActionResult> SaveHoliday(HolidayForm form, CancellationToken ct) =>
        Run(() => service.SaveHolidayAsync(form, ct), "holidays", "Holiday saved.", form.HolidayDate?.Year);

    [HttpPost]
    public Task<IActionResult> SetEligibility(int employeeId, int purposeId, bool eligible, string? remarks, CancellationToken ct) =>
        Run(() => service.SetEligibilityAsync(employeeId, purposeId, eligible, remarks, ct), "eligibility", "Eligibility saved.");

    [HttpPost]
    public Task<IActionResult> SetApprover(string target, int? employeeId, int? departmentId, byte level, int approverId, string reason, CancellationToken ct) =>
        Run(() => service.SetApproverAsync(target, employeeId, departmentId, level, approverId, reason, ct), "hierarchy", "Approver saved.");

    [HttpPost]
    public Task<IActionResult> RemoveApprover(int id, string reason, CancellationToken ct) =>
        Run(() => service.RemoveApproverAsync(id, reason, ct), "hierarchy", "Approver entry removed.");

    private async Task<IActionResult> Run(Func<Task> work, string tab, string ok, int? year = null)
    {
        if (!ModelState.IsValid)
        {
            TempData["Error"] = string.Join(" ", ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage));
            return RedirectToAction(nameof(Index), new { tab, year });
        }
        try { await work(); TempData["Success"] = ok; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Index), new { tab, year });
    }

    // ------------------------------------------------------------------ balances
    [HttpGet]
    public async Task<IActionResult> Balances(int? year, int? departmentId, int? employeeId, [FromQuery] ListQuery q, CancellationToken ct) =>
        View(await BalancesModelAsync(year ?? time.Today.Year, departmentId, employeeId, q, null, ct));

    [HttpPost]
    public async Task<IActionResult> SetOpening(int employeeId, int leaveTypeId, int year, decimal days, string reason, CancellationToken ct)
    {
        try { var changed = await service.SetOpeningAsync(employeeId, leaveTypeId, year, days, reason, ct); TempData["Success"] = changed ? "Opening balance saved." : "Value unchanged."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Balances), new { year, employeeId });
    }

    [HttpPost]
    public async Task<IActionResult> Adjust(int employeeId, int leaveTypeId, int year, decimal days, string reason, CancellationToken ct)
    {
        try { await service.AdjustAsync(employeeId, leaveTypeId, year, days, reason, ct); TempData["Success"] = "Adjustment recorded."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Balances), new { year, employeeId });
    }

    [HttpPost]
    [RequestSizeLimit(MaxCsvBytes + 64 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxCsvBytes + 64 * 1024)]
    public async Task<IActionResult> ImportBalances(IFormFile? file, string reason, int? year, CancellationToken ct)
    {
        IReadOnlyList<BalanceImportLine>? result = null;
        try
        {
            if (file is null || file.Length == 0) throw new ReviewException("Choose a CSV file.");
            if (file.Length > MaxCsvBytes) throw new ReviewException("The CSV file is larger than 2 MB.");
            await using var s = file.OpenReadStream();
            result = await service.ImportBalancesAsync(s, reason, ct);
            TempData["Success"] = $"{result.Count(r => r.Outcome == "Imported")} balance(s) imported, {result.Count(r => r.Outcome == "Unchanged")} unchanged, {result.Count(r => r.Outcome == "Error")} error(s).";
        }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return View("Balances", await BalancesModelAsync(year ?? time.Today.Year, null, null, new ListQuery(), result, ct));
    }

    private async Task<LeaveBalancesViewModel> BalancesModelAsync(int year, int? departmentId, int? employeeId, ListQuery q, IReadOnlyList<BalanceImportLine>? import, CancellationToken ct) => new()
    {
        Year = year, DepartmentId = departmentId, EmployeeId = employeeId,
        Rows = await service.BalancesAsync(year, departmentId, employeeId, q, ct),
        Ledger = employeeId is { } e ? await service.LedgerAsync(e, year, ct) : null,
        ImportResult = import,
        TrackedTypes = (await service.TypesAsync(ct)).Where(t => t.TracksBalance && t.IsActive).Select(t => new SelectItem(t.LeaveTypeID!.Value.ToString(), $"{t.LeaveTypeName} ({t.LeaveTypeCode})")).ToList(),
        Departments = await lookups.DepartmentsAsync(ct: ct), Employees = await lookups.EmployeesAsync(departmentId, false, ct)
    };
}
