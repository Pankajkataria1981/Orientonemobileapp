using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Application.Common;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Access;

namespace Orient.Admin.Controllers;

public sealed class AccessEmployeeRow
{
    public int EmployeeID { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public string? DepartmentName { get; set; }
    public string? UnitName { get; set; }
    public bool IsActive { get; set; }
    public string? Roles { get; set; }
    public string? ScopeOverride { get; set; }
    public int Overrides { get; set; }
    public int Assignments { get; set; }
    public int Total { get; set; }
}

public sealed class AccessIndexViewModel
{
    public PagedList<AccessEmployeeRow> Rows { get; init; } = new();
    public string? Search { get; init; }
    public int? DepartmentId { get; init; }
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
}

public sealed class OverrideField
{
    public string Code { get; set; } = "";
    /// <summary>"" = inherit (no override), "G" grant, "D" deny.</summary>
    public string? Effect { get; set; }
    /// <summary>Valid until (inclusive local date); empty = no expiry.</summary>
    public DateTime? Until { get; set; }
}

public sealed class AccessForm
{
    public bool RolesPosted { get; set; }
    public List<int>? RoleIds { get; set; }
    public List<OverrideField>? Overrides { get; set; }
    /// <summary>"" = role scope (no override).</summary>
    public string? DataScopeOverride { get; set; }
    public List<string>? Assignments { get; set; }
    public string? Reason { get; set; }
    public int? ExpectedAccessVersion { get; set; }
}

public sealed class AccessEditViewModel
{
    public UserAccessDto User { get; init; } = new();
    public AccessRolesResponse Roles { get; init; } = new();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Units { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<AccessAuditEntryDto> History { get; init; } = Array.Empty<AccessAuditEntryDto>();
    public IReadOnlySet<string> CallerPermissions { get; init; } = new HashSet<string>();
    public bool CallerIsSuperAdmin { get; init; }
    public string CallerScope { get; init; } = "self";
}

public sealed class AccessHistoryViewModel
{
    public IReadOnlyList<AccessAuditEntryDto> Rows { get; init; } = Array.Empty<AccessAuditEntryDto>();
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public int? EmployeeId { get; init; }
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
}

/// <summary>
/// Employee access management (design §1, §10): roles, per-permission grant / deny overrides with expiry and mandatory reason,
/// data-scope override and extra departments/units — all saved through the shared <see cref="AccessControlService"/>, which enforces
/// the H-01 rules (scope, subset rule, SuperAdmin protection, last SuperAdmin, optimistic concurrency) and writes the audit.
/// </summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.AccessManage)]
public sealed class AccessController(AccessControlService access, PortalActor actor, Db db, IScopeResolver scopes, LookupRepository lookups,
    PortalTime time, ICurrentUser me) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(string? search, int? departmentId, [FromQuery] ListQuery q, CancellationToken ct)
    {
        var scope = await scopes.GetAsync(ct);
        var p = scope.AddTo(new DynamicParameters());
        p.Add("search", string.IsNullOrWhiteSpace(search) ? null : "%" + search.Trim() + "%");
        p.Add("departmentId", departmentId);
        p.Add("Offset", q.Offset);
        p.Add("PageSize", q.PageSize);
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<AccessEmployeeRow>(new CommandDefinition($@"
SELECT e.EmployeeID, e.EmployeeCode, e.FullName, d.DepartmentName, u.UnitName, e.IsActive,
       STUFF((SELECT N', ' + r.RoleName FROM dbo.AppUserRole AS ur JOIN dbo.AppRole AS r ON r.RoleID = ur.RoleID
              WHERE ur.EmployeeID = e.EmployeeID ORDER BY r.RoleName FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, N'') AS Roles,
       ds.DataScope AS ScopeOverride,
       (SELECT COUNT(*) FROM dbo.AppUserPermissionOverride AS o WHERE o.EmployeeID = e.EmployeeID AND (o.ExpiresUtc IS NULL OR o.ExpiresUtc > SYSUTCDATETIME())) AS Overrides,
       (SELECT COUNT(*) FROM dbo.AppUserScopeAssignment AS a WHERE a.EmployeeID = e.EmployeeID) AS Assignments,
       COUNT(*) OVER () AS Total
FROM dbo.AppEmployee AS e
LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
LEFT JOIN dbo.AppUnit AS u ON u.UnitID = e.UnitID
LEFT JOIN dbo.AppUserDataScope AS ds ON ds.EmployeeID = e.EmployeeID
WHERE {scope.Sql("e.EmployeeID")}
  AND (@search IS NULL OR e.FullName LIKE @search OR e.EmployeeCode LIKE @search)
  AND (@departmentId IS NULL OR e.DepartmentID = @departmentId)
ORDER BY e.IsActive DESC, e.FullName OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", p, cancellationToken: ct));
        return View(new AccessIndexViewModel
        {
            Rows = PagedList<AccessEmployeeRow>.From(rows, q, r => r.Total), Search = search, DepartmentId = departmentId,
            Departments = await lookups.DepartmentsAsync(ct: ct)
        });
    }

    [HttpGet]
    public async Task<IActionResult> Edit(int id, CancellationToken ct)
    {
        try { return View(await ModelAsync(id, ct)); }
        catch (OrientApiException ex) { return StatusPage(ex); }
    }

    [HttpPost]
    public async Task<IActionResult> Save(int id, AccessForm form, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        var overrides = new List<PermissionOverrideInput>();
        foreach (var o in form.Overrides ?? new List<OverrideField>())
        {
            var effect = o.Effect?.Trim().ToUpperInvariant();
            if (effect is not ("G" or "D")) continue;
            overrides.Add(new PermissionOverrideInput
            {
                PermissionCode = o.Code.Trim(), Effect = effect,
                ExpiresUtc = o.Until is { } d ? time.ToUtc(d.Date.AddDays(1)) : null
            });
        }
        var assignments = new List<ScopeAssignmentDto>();
        foreach (var a in form.Assignments ?? new List<string>())
        {
            var parts = a.Split(':');
            if (parts.Length == 2 && (parts[0] is "D" or "U") && int.TryParse(parts[1], out var sid) && sid > 0)
                assignments.Add(new ScopeAssignmentDto { ScopeType = parts[0], ScopeId = sid });
        }
        var req = new UpdateUserAccessRequest
        {
            RoleIds = form.RolesPosted ? (form.RoleIds ?? new List<int>()) : null,
            Overrides = overrides,
            SetDataScope = true,
            DataScopeOverride = string.IsNullOrWhiteSpace(form.DataScopeOverride) ? null : form.DataScopeOverride.Trim(),
            ScopeAssignments = assignments,
            Reason = form.Reason ?? "",
            ExpectedAccessVersion = form.ExpectedAccessVersion
        };
        try
        {
            var r = await access.UpdateUserAccessAsync(caller, id, req, ct);
            TempData["Success"] = $"Access saved (access version {r.AccessVersion}, {r.EffectivePermissions.Count} effective permissions). It is effective immediately in the portal and within 30 seconds in the app/API.";
        }
        catch (OrientApiException ex) { TempData["Error"] = ex.Describe(); }
        return RedirectToAction(nameof(Edit), new { id });
    }

    /// <summary>Removes one override (grant or deny) — the permission then follows the roles again.</summary>
    [HttpPost]
    public async Task<IActionResult> RevokeOverride(int id, string code, string? reason, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        try
        {
            var current = await access.GetUserAccessAsync(caller, id, ct);
            var keep = current.Overrides.Where(o => !o.IsExpired && o.PermissionCode != code)
                .Select(o => new PermissionOverrideInput { PermissionCode = o.PermissionCode, Effect = o.Effect, ExpiresUtc = o.ExpiresUtc }).ToList();
            await access.UpdateUserAccessAsync(caller, id, new UpdateUserAccessRequest
            {
                Overrides = keep, Reason = reason ?? "", ExpectedAccessVersion = current.AccessVersion
            }, ct);
            TempData["Success"] = $"Override for {code} revoked.";
        }
        catch (OrientApiException ex) { TempData["Error"] = ex.Describe(); }
        return RedirectToAction(nameof(Edit), new { id });
    }

    [HttpGet]
    public async Task<IActionResult> History(int? employeeId, DateTime? from, DateTime? to, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        var toLocal = (to ?? time.Today).Date;
        var fromLocal = (from ?? toLocal.AddDays(-30)).Date;
        try
        {
            var (fu, tu) = time.DayRangeUtc(fromLocal, toLocal);
            return View(new AccessHistoryViewModel
            {
                Rows = await access.GetAuditAsync(caller, employeeId, fu, tu, ct), From = fromLocal, To = toLocal, EmployeeId = employeeId,
                Employees = await lookups.EmployeesAsync(activeOnly: false, ct: ct)
            });
        }
        catch (OrientApiException ex) { return StatusPage(ex); }
    }

    private async Task<AccessEditViewModel> ModelAsync(int id, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        var user = await access.GetUserAccessAsync(caller, id, ct);
        var roles = await access.GetRolesAsync(caller, ct);
        using var cn = await db.OpenAsync(ct);
        var units = (await cn.QueryAsync<(int Id, string Code, string Name)>(new CommandDefinition(
            "SELECT UnitID, UnitCode, UnitName FROM dbo.AppUnit WHERE IsActive = 1 ORDER BY UnitName", cancellationToken: ct)))
            .Select(u => new SelectItem(u.Id.ToString(), $"{u.Name} ({u.Code})")).ToList();
        var isSuper = await cn.ExecuteScalarAsync<int>(new CommandDefinition(@"
SELECT COUNT(*) FROM dbo.AppUserRole AS ur JOIN dbo.AppRole AS r ON r.RoleID = ur.RoleID AND r.RoleName = @name AND r.IsActive = 1
WHERE ur.EmployeeID = @me", new { name = Roles.SuperAdmin, me = caller.EmployeeId }, cancellationToken: ct)) > 0;
        return new AccessEditViewModel
        {
            User = user, Roles = roles, Departments = await lookups.DepartmentsAsync(ct: ct), Units = units,
            History = await access.GetAuditAsync(caller, id, DateTime.UtcNow.AddYears(-2), DateTime.UtcNow, ct),
            CallerPermissions = caller.Permissions, CallerIsSuperAdmin = isSuper, CallerScope = me.DataScope
        };
    }

    private ViewResult StatusPage(OrientApiException ex)
    {
        Response.StatusCode = ex.Status;
        return View("~/Views/Home/Status.cshtml", new Models.StatusPageModel(ex.Status, ex.Status == 404 ? "Not found" : "Access denied", ex.Describe()));
    }
}
