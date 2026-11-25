using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class SyncHealthViewModel
{
    public bool OnlyProblems { get; init; }
    public int? DepartmentId { get; init; }
    public IReadOnlyList<SyncHealthRow> Devices { get; init; } = Array.Empty<SyncHealthRow>();
    public PagedList<MissingEvidenceRow> Missing { get; init; } = new();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
}

/// <summary>Pending synchronisation: per-device backlog (vw_AppDeviceSyncHealth via usp_Report_SyncHealth) and evidence declared but not received.</summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.DeviceManage)]
public sealed class SyncHealthController(SyncRepository repo, LookupRepository lookups, IScopeResolver scopes) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(bool? onlyProblems, int? departmentId, [FromQuery] ListQuery q, CancellationToken ct)
    {
        var scope = await scopes.GetAsync(ct);
        var only = onlyProblems ?? false;
        return View(new SyncHealthViewModel
        {
            OnlyProblems = only, DepartmentId = departmentId,
            Devices = await repo.HealthAsync(only, departmentId, scope, ct),
            Missing = await repo.MissingEvidenceAsync(scope, departmentId, q, ct),
            Departments = await lookups.DepartmentsAsync(ct: ct)
        });
    }
}
