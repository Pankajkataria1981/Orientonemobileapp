using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Services;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class SettingsViewModel
{
    public long Version { get; init; }
    public IReadOnlyList<SettingRow> Global { get; init; } = Array.Empty<SettingRow>();
    public IReadOnlyList<SettingRow> Overrides { get; init; } = Array.Empty<SettingRow>();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
    public string? Category { get; init; }
}

/// <summary>All AppSettings grouped by category, per-department / per-employee overrides, history. Saved only via usp_AppSettings_Set.</summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.SettingsManage)]
public sealed class SettingsController(SettingsRepository repo, SettingsService service, LookupRepository lookups) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(string? category, CancellationToken ct)
    {
        var (version, global, overrides) = await repo.AllAsync(ct);
        return View(new SettingsViewModel
        {
            Version = version, Global = global, Overrides = overrides, Category = category,
            Departments = await lookups.DepartmentsAsync(ct: ct), Employees = await lookups.EmployeesAsync(ct: ct)
        });
    }

    [HttpPost]
    public async Task<IActionResult> Set(string key, string scopeType, int? scopeId, int? departmentScopeId, int? employeeScopeId, string? value, string reason, bool remove, string? category, CancellationToken ct)
    {
        scopeId ??= scopeType == "Department" ? departmentScopeId : scopeType == "Employee" ? employeeScopeId : null;
        try
        {
            if (scopeType != "Global" && scopeId is null) throw new ReviewException("Choose the department or employee for the override.");
            var r = await service.SetAsync(key, scopeType, scopeId, remove ? null : value, reason, ct);
            TempData["Success"] = r.Changed ? $"{key} saved ({scopeType}). Settings version is now {r.SettingsVersion}; phones pick it up at their next settings sync."
                                            : $"{key}: value unchanged, version not bumped.";
        }
        catch (ReviewException ex) { TempData["Error"] = $"{key}: {ex.Message}"; }
        return RedirectToAction(nameof(Index), new { category });
    }

    [HttpGet]
    public async Task<IActionResult> History(string? key, [FromQuery] ListQuery q, CancellationToken ct)
    {
        ViewData["Key"] = key;
        return View(await repo.HistoryAsync(key, q, ct));
    }
}
