using System.ComponentModel.DataAnnotations;
using System.Data;
using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Domain;
using Orient.Infrastructure.Access;
using Orient.Infrastructure.Core;

namespace Orient.Admin.Controllers;

public sealed class UnitForm
{
    public int? UnitID { get; set; }
    [Required, StringLength(30), RegularExpression("^[A-Za-z0-9_\\-]+$", ErrorMessage = "Code: letters, digits, - and _ only")] public string UnitCode { get; set; } = "";
    [Required, StringLength(150)] public string UnitName { get; set; } = "";
    [StringLength(150)] public string? UnitNameHindi { get; set; }
    public int? DepartmentID { get; set; }
    public bool IsActive { get; set; } = true;
    public string? DepartmentName { get; set; }
    public int Employees { get; set; }
}

public sealed class UnitMembersViewModel
{
    public UnitForm Unit { get; init; } = new();
    public IReadOnlyList<(int EmployeeID, string EmployeeCode, string FullName, string? DepartmentName, bool IsActive)> Members { get; init; } =
        Array.Empty<(int, string, string, string?, bool)>();
    public IReadOnlyList<SelectItem> Candidates { get; init; } = Array.Empty<SelectItem>();
}

/// <summary>
/// Unit master (design §1.3 AppUnit) under Organisation: create / edit / deactivate (no deletes) and assignment of employees'
/// AppEmployee.UnitID (employees in the editor's scope only). Unit changes touch the employees' AccessVersion (scope of viewers with
/// unit assignments changes). Audited (AppAuditLog + AppAuditEvent).
/// </summary>
public sealed class UnitService(Db db, PortalAudit audit, ICurrentUser me, IScopeResolver scopes, IPermissionResolver resolver)
{
    public async Task<int> SaveAsync(UnitForm f, CancellationToken ct)
    {
        var p = new { f.UnitID, Code = f.UnitCode.Trim().ToUpperInvariant(), Name = f.UnitName.Trim(), Hindi = string.IsNullOrWhiteSpace(f.UnitNameHindi) ? null : f.UnitNameHindi.Trim(),
                      f.DepartmentID, f.IsActive, me = me.EmployeeId };
        try
        {
            return await db.InTransactionAsync(async (cn, tx) =>
            {
                if (f.UnitID is null)
                {
                    var id = await cn.ExecuteScalarAsync<int>(new CommandDefinition(@"
INSERT dbo.AppUnit (UnitCode, UnitName, UnitNameHindi, DepartmentID, IsActive, CreatedByEmployeeID) VALUES (@Code, @Name, @Hindi, @DepartmentID, @IsActive, @me);
SELECT CAST(SCOPE_IDENTITY() AS INT);", p, tx, cancellationToken: ct));
                    await audit.WriteAsync(cn, tx, "UnitCreated", "AppUnit", id, null, new { p.Code, p.Name, p.Hindi, p.DepartmentID, p.IsActive }, ct);
                    return id;
                }
                var old = await cn.QuerySingleOrDefaultAsync<UnitForm>(new CommandDefinition(
                    "SELECT UnitID, UnitCode, UnitName, UnitNameHindi, DepartmentID, IsActive FROM dbo.AppUnit WITH (UPDLOCK) WHERE UnitID = @UnitID", new { f.UnitID }, tx, cancellationToken: ct))
                    ?? throw new ReviewException("Unit not found.");
                if (old.IsActive && !f.IsActive)
                {
                    var n = await cn.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM dbo.AppEmployee WHERE UnitID = @UnitID AND IsActive = 1", new { f.UnitID }, tx, cancellationToken: ct));
                    if (n > 0) throw new ReviewException($"The unit still has {n} active employee(s); move them first.");
                }
                await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppUnit SET UnitCode = @Code, UnitName = @Name, UnitNameHindi = @Hindi, DepartmentID = @DepartmentID, IsActive = @IsActive,
       UpdatedUtc = SYSUTCDATETIME(), UpdatedByEmployeeID = @me WHERE UnitID = @UnitID", p, tx, cancellationToken: ct));
                await audit.WriteAsync(cn, tx, "UnitUpdated", "AppUnit", f.UnitID,
                    new { old.UnitCode, old.UnitName, old.UnitNameHindi, old.DepartmentID, old.IsActive }, new { p.Code, p.Name, p.Hindi, p.DepartmentID, p.IsActive }, ct);
                return f.UnitID.Value;
            }, ct);
        }
        catch (Exception ex) when (SqlErrorClassifier.IsUniqueViolation(ex)) { throw new ReviewException("This unit code already exists."); }
    }

    /// <summary>Sets AppEmployee.UnitID (null = remove from the unit) for employees in the caller's scope.</summary>
    public async Task<int> AssignAsync(int? unitId, IReadOnlyCollection<int> employeeIds, string reason, CancellationToken ct)
    {
        reason = (reason ?? "").Trim();
        if (reason.Length < 3) throw new ReviewException("A reason is required.");
        if (employeeIds.Count == 0) throw new ReviewException("Select at least one employee.");
        foreach (var e in employeeIds)
            if (!await scopes.CanAccessEmployeeAsync(e, ct)) throw new ReviewException("One or more employees are outside your data scope.");
        var n = await db.InTransactionAsync(async (cn, tx) =>
        {
            if (unitId is not null && await cn.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COUNT(*) FROM dbo.AppUnit WHERE UnitID = @unitId AND IsActive = 1", new { unitId }, tx, cancellationToken: ct)) == 0)
                throw new ReviewException("Unit not found or inactive.");
            var changed = 0;
            foreach (var id in employeeIds.Distinct())
            {
                var old = await cn.QuerySingleOrDefaultAsync<int?>(new CommandDefinition(
                    "SELECT UnitID FROM dbo.AppEmployee WITH (UPDLOCK) WHERE EmployeeID = @id", new { id }, tx, cancellationToken: ct));
                if (old == unitId) continue;
                await cn.ExecuteAsync(new CommandDefinition(
                    "UPDATE dbo.AppEmployee SET UnitID = @unitId, UpdatedUtc = SYSUTCDATETIME(), UpdatedByEmployeeID = @me WHERE EmployeeID = @id",
                    new { unitId, id, me = me.EmployeeId }, tx, cancellationToken: ct));
                await cn.ExecuteAsync(new CommandDefinition("dbo.usp_AppAccess_Touch", new { EmployeeID = id, RoleID = (int?)null }, tx,
                    commandType: CommandType.StoredProcedure, cancellationToken: ct));
                await audit.WriteAsync(cn, tx, "EmployeeUnitChanged", "AppEmployee", id, new { UnitID = old }, new { UnitID = unitId, Reason = reason }, ct);
                changed++;
            }
            return changed;
        }, ct);
        resolver.EvictAll();   // viewers whose scope includes units see a different employee set
        return n;
    }
}

[Authorize(Policy = Permissions.PolicyPrefix + Permissions.EmployeeManage)]
public sealed class UnitController(Db db, UnitService service, LookupRepository lookups, IScopeResolver scopes) : Controller
{
    private const string Select = @"
SELECT u.UnitID, u.UnitCode, u.UnitName, u.UnitNameHindi, u.DepartmentID, u.IsActive, d.DepartmentName,
       (SELECT COUNT(*) FROM dbo.AppEmployee AS e WHERE e.UnitID = u.UnitID AND e.IsActive = 1) AS Employees
FROM dbo.AppUnit AS u LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = u.DepartmentID";

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return View((await cn.QueryAsync<UnitForm>(new CommandDefinition(Select + " ORDER BY u.IsActive DESC, u.UnitName", cancellationToken: ct))).ToList());
    }

    [HttpGet]
    public async Task<IActionResult> Edit(int? id, CancellationToken ct)
    {
        UnitForm? f = new();
        if (id is not null)
        {
            using var cn = await db.OpenAsync(ct);
            f = await cn.QuerySingleOrDefaultAsync<UnitForm>(new CommandDefinition(Select + " WHERE u.UnitID = @id", new { id }, cancellationToken: ct));
        }
        if (f is null) return NotFound();
        ViewData["Departments"] = await lookups.DepartmentsAsync(ct: ct);
        return View(f);
    }

    [HttpPost]
    public async Task<IActionResult> Save(UnitForm form, CancellationToken ct)
    {
        if (ModelState.IsValid)
        {
            try { var id = await service.SaveAsync(form, ct); TempData["Success"] = $"Unit {form.UnitCode} saved."; return RedirectToAction(nameof(Members), new { id }); }
            catch (ReviewException ex) { ModelState.AddModelError("", ex.Message); }
        }
        ViewData["Departments"] = await lookups.DepartmentsAsync(ct: ct);
        return View("Edit", form);
    }

    [HttpGet]
    public async Task<IActionResult> Members(int id, CancellationToken ct)
    {
        var scope = await scopes.GetAsync(ct);
        using var cn = await db.OpenAsync(ct);
        var unit = await cn.QuerySingleOrDefaultAsync<UnitForm>(new CommandDefinition(Select + " WHERE u.UnitID = @id", new { id }, cancellationToken: ct));
        if (unit is null) return NotFound();
        var p = scope.AddTo(new DynamicParameters());
        p.Add("id", id);
        var members = (await cn.QueryAsync<(int, string, string, string?, bool)>(new CommandDefinition($@"
SELECT e.EmployeeID, e.EmployeeCode, e.FullName, d.DepartmentName, e.IsActive FROM dbo.AppEmployee AS e
LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
WHERE e.UnitID = @id AND {scope.Sql("e.EmployeeID")} ORDER BY e.FullName", p, cancellationToken: ct))).ToList();
        var memberIds = members.Select(m => m.Item1.ToString()).ToHashSet();
        return View(new UnitMembersViewModel
        {
            Unit = unit, Members = members,
            Candidates = (await lookups.EmployeesAsync(ct: ct)).Where(e => !memberIds.Contains(e.Value)).ToList()
        });
    }

    [HttpPost]
    public async Task<IActionResult> Assign(int id, List<int>? employeeIds, string reason, CancellationToken ct)
    {
        try { var n = await service.AssignAsync(id, employeeIds ?? new List<int>(), reason, ct); TempData["Success"] = $"{n} employee(s) assigned to the unit."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Members), new { id });
    }

    [HttpPost]
    public async Task<IActionResult> Remove(int id, int employeeId, string reason, CancellationToken ct)
    {
        try { await service.AssignAsync(null, new[] { employeeId }, reason, ct); TempData["Success"] = "Employee removed from the unit."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Members), new { id });
    }
}
