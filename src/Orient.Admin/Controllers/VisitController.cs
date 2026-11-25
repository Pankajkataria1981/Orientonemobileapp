using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class VisitDashboardViewModel
{
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public int? DepartmentId { get; init; }
    public IReadOnlyList<VisitSummaryRow> Rows { get; init; } = Array.Empty<VisitSummaryRow>();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
}

public sealed class VisitHistoryViewModel
{
    public VisitFilter Filter { get; init; } = new();
    public PagedList<VisitListRow> Rows { get; init; } = new();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Types { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Purposes { get; init; } = Array.Empty<SelectItem>();
}

public sealed class VisitDetailsViewModel
{
    public VisitDetail Item { get; init; } = new();
    public IReadOnlyList<EvidenceBrief> Evidence { get; init; } = Array.Empty<EvidenceBrief>();
    public IReadOnlyList<VerificationResultRow> Rules { get; init; } = Array.Empty<VerificationResultRow>();
    public IReadOnlyList<ApprovalRow> Approvals { get; init; } = Array.Empty<ApprovalRow>();
    public IReadOnlyList<VisitActivityRow> Activities { get; init; } = Array.Empty<VisitActivityRow>();
    public IReadOnlyList<FollowUpRow> FollowUps { get; init; } = Array.Empty<FollowUpRow>();
    public MapOptions Map { get; init; } = new();
}

/// <summary>Visit dashboard (VisitDashboard), history (VisitHistory) and details (VisitDetails) with approve / reject.</summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.VisitView)]
public sealed class VisitController(
    VisitRepository repo, AttendanceRepository common, ActivityRepository activity, LookupRepository lookups, IScopeResolver scopes,
    ReviewService review, DataAccessLogger accessLog, PortalTime time, IOptions<MapOptions> map) : Controller
{
    [HttpGet]
    public IActionResult Index() => RedirectToAction(nameof(Dashboard));

    [HttpGet]
    public async Task<IActionResult> Dashboard(DateTime? from, DateTime? to, int? departmentId, CancellationToken ct)
    {
        var f = (from ?? time.Today.AddDays(-6)).Date;
        var t = (to ?? time.Today).Date;
        if (t < f) (f, t) = (t, f);
        var scope = await scopes.GetAsync(ct);
        return View(new VisitDashboardViewModel
        {
            From = f, To = t, DepartmentId = departmentId,
            Rows = await repo.SummaryAsync(f, t, departmentId, null, scope, ct),
            Departments = await lookups.DepartmentsAsync(ct: ct)
        });
    }

    [HttpGet]
    public async Task<IActionResult> History([FromQuery] VisitFilter f, CancellationToken ct)
    {
        if (f.From is null && f.To is null) { f.From = time.Today.AddDays(-6); f.To = time.Today; }
        var scope = await scopes.GetAsync(ct);
        return View(new VisitHistoryViewModel
        {
            Filter = f, Rows = await repo.ListAsync(f, scope, ct),
            Departments = await lookups.DepartmentsAsync(ct: ct), Employees = await lookups.EmployeesAsync(f.DepartmentId, activeOnly: false, ct: ct),
            Types = await lookups.VisitTypesAsync(ct), Purposes = await lookups.VisitPurposesAsync(ct)
        });
    }

    [HttpGet]
    public async Task<IActionResult> Details(Guid id, CancellationToken ct)
    {
        var item = await repo.GetAsync(id, ct);
        if (item is null) return NotFound();
        if (!await scopes.CanAccessEmployeeAsync(item.EmployeeID, ct)) return Forbid();
        await accessLog.LogAsync("VisitDetail", item.EmployeeID, "AppVisitMaster", id.ToString(), "Visit details incl. check-in/out location", ct);
        var (acts, follow) = await repo.ExtrasAsync(id, ct);
        return View(new VisitDetailsViewModel
        {
            Item = item,
            Evidence = await activity.EvidenceForOwnerAsync((byte)OwnerType.Visit, id, ct),
            Rules = await common.VerificationAsync((byte)OwnerType.Visit, id, ct),
            Approvals = await common.ApprovalsAsync((byte)OwnerType.Visit, id, ct),
            Activities = acts, FollowUps = follow, Map = map.Value
        });
    }

    [HttpPost]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.VisitApprove)]
    public async Task<IActionResult> Review(Guid id, VerificationStatus decision, string remarks, CancellationToken ct)
    {
        var item = await repo.GetAsync(id, ct);
        if (item is null) return NotFound();
        if (!await scopes.CanAccessEmployeeAsync(item.EmployeeID, ct)) return Forbid();
        try
        {
            await review.ReviewAsync(OwnerType.Visit, id, decision, remarks, ct);
            TempData["Success"] = $"Visit marked as {Labels.Verification((byte)decision)}.";
        }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Details), new { id });
    }
}
