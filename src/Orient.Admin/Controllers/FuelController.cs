using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class FuelIndexViewModel
{
    public FuelFilter Filter { get; init; } = new();
    public PagedList<FuelListRow> Rows { get; init; } = new();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Vehicles { get; init; } = Array.Empty<SelectItem>();
}

public sealed class FuelDetailsViewModel
{
    public FuelDetail Item { get; init; } = new();
    public IReadOnlyList<EvidenceBrief> Evidence { get; init; } = Array.Empty<EvidenceBrief>();
    public IReadOnlyList<OcrRow> Ocr { get; init; } = Array.Empty<OcrRow>();
    public IReadOnlyList<FuelCorrectionRow> Corrections { get; init; } = Array.Empty<FuelCorrectionRow>();
    public IReadOnlyList<FuelAlertRow> Alerts { get; init; } = Array.Empty<FuelAlertRow>();
    public IReadOnlyList<VerificationResultRow> Rules { get; init; } = Array.Empty<VerificationResultRow>();
    public IReadOnlyList<ApprovalRow> Approvals { get; init; } = Array.Empty<ApprovalRow>();
    public MapOptions Map { get; init; } = new();
}

/// <summary>Fuel transactions: list, evidence comparison, OCR device vs server vs final, corrections, rule explanations, review.</summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.FuelView)]
public sealed class FuelController(
    FuelRepository repo, AttendanceRepository common, ActivityRepository activity, LookupRepository lookups, IScopeResolver scopes,
    ReviewService review, FuelService fuel, DataAccessLogger accessLog, PortalTime time, IOptions<MapOptions> map) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index([FromQuery] FuelFilter f, CancellationToken ct)
    {
        if (f.From is null && f.To is null && f.Status is null && f.Bill is null) { f.From = time.Today.AddDays(-30); f.To = time.Today; }
        var scope = await scopes.GetAsync(ct);
        return View(new FuelIndexViewModel
        {
            Filter = f, Rows = await repo.ListAsync(f, scope, ct), Departments = await lookups.DepartmentsAsync(ct: ct),
            Employees = await lookups.EmployeesAsync(f.DepartmentId, activeOnly: false, ct: ct), Vehicles = await lookups.VehiclesAsync(ct)
        });
    }

    [HttpGet]
    public async Task<IActionResult> Details(Guid id, CancellationToken ct)
    {
        var item = await repo.GetAsync(id, ct);
        if (item is null) return NotFound();
        if (!await scopes.CanAccessEmployeeAsync(item.EmployeeID, ct)) return Forbid();
        await accessLog.LogAsync("FuelDetail", item.EmployeeID, "AppFuelTransaction", id.ToString(), "Fuel transaction details incl. location", ct);
        var (ocr, corr, alerts) = await repo.ExtrasAsync(id, ct);
        return View(new FuelDetailsViewModel
        {
            Item = item, Evidence = await activity.EvidenceForOwnerAsync((byte)OwnerType.Fuel, id, ct), Ocr = ocr, Corrections = corr, Alerts = alerts,
            Rules = await common.VerificationAsync((byte)OwnerType.Fuel, id, ct), Approvals = await common.ApprovalsAsync((byte)OwnerType.Fuel, id, ct),
            Map = map.Value
        });
    }

    [HttpPost]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.FuelVerify)]
    public async Task<IActionResult> Review(Guid id, VerificationStatus decision, string remarks, CancellationToken ct)
    {
        var item = await repo.GetAsync(id, ct);
        if (item is null) return NotFound();
        if (!await scopes.CanAccessEmployeeAsync(item.EmployeeID, ct)) return Forbid();
        try { await review.ReviewAsync(OwnerType.Fuel, id, decision, remarks, ct); TempData["Success"] = $"Fuel transaction marked as {Labels.Verification((byte)decision)}."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.FuelVerify)]
    public async Task<IActionResult> Correct(Guid id, string field, string value, string reason, CancellationToken ct)
    {
        var item = await repo.GetAsync(id, ct);
        if (item is null) return NotFound();
        if (!await scopes.CanAccessEmployeeAsync(item.EmployeeID, ct)) return Forbid();
        try { await fuel.CorrectAsync(id, field, value, reason, ct); TempData["Success"] = $"{field} corrected; the change is recorded in the correction audit."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Details), new { id });
    }
}
