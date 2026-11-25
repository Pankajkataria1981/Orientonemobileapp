using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class AttendanceIndexViewModel
{
    public AttendanceFilter Filter { get; init; } = new();
    public PagedList<AttendanceListRow> Rows { get; init; } = new();
    public IReadOnlyList<CorrectionRow> PendingCorrections { get; init; } = Array.Empty<CorrectionRow>();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Locations { get; init; } = Array.Empty<SelectItem>();
}

public sealed class AttendanceDetailsViewModel
{
    public AttendanceDetail Item { get; init; } = new();
    public IReadOnlyList<EvidenceBrief> Evidence { get; init; } = Array.Empty<EvidenceBrief>();
    public IReadOnlyList<VerificationResultRow> Rules { get; init; } = Array.Empty<VerificationResultRow>();
    public IReadOnlyList<ApprovalRow> Approvals { get; init; } = Array.Empty<ApprovalRow>();
    public IReadOnlyList<CorrectionRow> Corrections { get; init; } = Array.Empty<CorrectionRow>();
    public IReadOnlyList<SelectItem> Locations { get; init; } = Array.Empty<SelectItem>();
    public MapOptions Map { get; init; } = new();
}

[Authorize(Policy = Permissions.PolicyPrefix + Permissions.AttendanceView)]
public sealed class AttendanceController(
    AttendanceRepository repo, ActivityRepository activity, LookupRepository lookups, IScopeResolver scopes,
    ReviewService review, AttendanceService attendance, DataAccessLogger accessLog, PortalTime time, IOptions<MapOptions> map) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index([FromQuery] AttendanceFilter f, CancellationToken ct)
    {
        if (f.From is null && f.To is null && f.Status is null) { f.From = time.Today; f.To = time.Today; }
        var scope = await scopes.GetAsync(ct);
        return View(new AttendanceIndexViewModel
        {
            Filter = f,
            Rows = await repo.ListAsync(f, scope, ct),
            PendingCorrections = HttpContext.RequestServices.GetRequiredService<ICurrentUser>().Has(Permissions.AttendanceCorrect)
                ? await repo.CorrectionsAsync(null, 1, scope, 50, ct) : Array.Empty<CorrectionRow>(),
            Departments = await lookups.DepartmentsAsync(ct: ct),
            Employees = await lookups.EmployeesAsync(f.DepartmentId, activeOnly: false, ct: ct),
            Locations = await lookups.ReportingLocationsAsync(ct)
        });
    }

    [HttpGet]
    public async Task<IActionResult> Details(Guid id, CancellationToken ct)
    {
        var item = await repo.GetAsync(id, ct);
        if (item is null) return NotFound();
        if (!await scopes.CanAccessEmployeeAsync(item.EmployeeID, ct)) return Forbid();
        await accessLog.LogAsync("AttendanceDetail", item.EmployeeID, "AppAttendance", id.ToString(), "Attendance details incl. location", ct);
        var scope = await scopes.GetAsync(ct);
        return View(new AttendanceDetailsViewModel
        {
            Item = item,
            Evidence = await activity.EvidenceForOwnerAsync((byte)OwnerType.Attendance, id, ct),
            Rules = await repo.VerificationAsync((byte)OwnerType.Attendance, id, ct),
            Approvals = await repo.ApprovalsAsync((byte)OwnerType.Attendance, id, ct),
            Corrections = await repo.CorrectionsAsync(id, null, scope, 100, ct),
            Locations = await lookups.ReportingLocationsAsync(ct),
            Map = map.Value
        });
    }

    [HttpPost]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.AttendanceVerify)]
    public async Task<IActionResult> Review(Guid id, VerificationStatus decision, string remarks, CancellationToken ct)
    {
        var item = await repo.GetAsync(id, ct);
        if (item is null) return NotFound();
        if (!await scopes.CanAccessEmployeeAsync(item.EmployeeID, ct)) return Forbid();
        try
        {
            await review.ReviewAsync(OwnerType.Attendance, id, decision, remarks, ct);
            TempData["Success"] = $"Attendance marked as {Labels.Verification((byte)decision)}.";
        }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.AttendanceCorrect)]
    public async Task<IActionResult> Correct(Guid id, string field, string newValue, string reason, CancellationToken ct)
    {
        var item = await repo.GetAsync(id, ct);
        if (item is null) return NotFound();
        if (!await scopes.CanAccessEmployeeAsync(item.EmployeeID, ct)) return Forbid();
        try
        {
            await attendance.CorrectAsync(id, field, newValue, reason, ct);
            TempData["Success"] = "Correction applied and recorded in the correction log.";
        }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.AttendanceCorrect)]
    public async Task<IActionResult> DecideCorrection(long correctionId, bool approve, string remarks, string? returnUrl, CancellationToken ct)
    {
        try
        {
            await attendance.DecideAsync(correctionId, approve, remarks, empId => scopes.CanAccessEmployeeAsync(empId, ct), ct);
            TempData["Success"] = approve ? "Correction approved." : "Correction rejected.";
        }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return Url.IsLocalUrl(returnUrl) ? LocalRedirect(returnUrl!) : RedirectToAction(nameof(Index));
    }
}
