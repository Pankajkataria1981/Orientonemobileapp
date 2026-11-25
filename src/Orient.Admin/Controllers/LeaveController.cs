using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Application.Common;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Access;
using Orient.Infrastructure.Leave;

namespace Orient.Admin.Controllers;

public sealed class LeaveIndexViewModel
{
    public LeaveFilter Filter { get; init; } = new();
    public PagedList<LeaveListRow> Rows { get; init; } = new();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
    public int PendingForMe { get; init; }
}

public sealed class LeaveDetailsViewModel
{
    public LeaveRequestDto Request { get; init; } = new();
    public Guid DecisionIntentId { get; init; }
    public bool IsHr { get; init; }
}

/// <summary>
/// Leave requests (design §4, §10): scoped list with filters, details with approval steps and attachments, decisions through the shared
/// <see cref="LeaveService.DecideAsync"/> (approver of the current level, or HR override with leave.admin — audited as such).
/// </summary>
[Authorize(Policy = PortalPolicies.LeaveAny)]
public sealed class LeaveController(LeaveAdminService admin, LeaveService leave, PortalActor actor, LookupRepository lookups) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index([FromQuery] LeaveFilter f, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        var pending = 0;
        if (caller.HasAny(Permissions.LeaveApproveTeam, Permissions.LeaveAdmin))
            pending = (await leave.ApprovalsAsync(caller, ct)).Count(r => r.CanDecide);
        return View(new LeaveIndexViewModel
        {
            Filter = f, Rows = await admin.RequestsAsync(f, ct), PendingForMe = pending,
            Departments = await lookups.DepartmentsAsync(ct: ct), Employees = await lookups.EmployeesAsync(f.DepartmentId, false, ct)
        });
    }

    [HttpGet]
    public async Task<IActionResult> Details(Guid id, CancellationToken ct)
    {
        try
        {
            var caller = await actor.GetAsync(ct);
            return View(new LeaveDetailsViewModel
            {
                Request = await leave.DetailsAsync(caller, id, ct), DecisionIntentId = Guid.NewGuid(), IsHr = caller.Has(Permissions.LeaveAdmin)
            });
        }
        catch (OrientApiException ex) when (ex.Status == 404) { return NotFound(); }
    }

    /// <summary>
    /// <paramref name="intentId"/> is generated when the details page is rendered, so a double-submitted form is idempotent while
    /// every new decision (new page view) gets a new DecisionIntentId.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Decide(Guid id, Guid intentId, LeaveDecision decision, string? remarks, CancellationToken ct)
    {
        try
        {
            var caller = await actor.GetAsync(ct);
            var r = await leave.DecideAsync(caller, id, new LeaveDecisionRequest
            {
                DecisionIntentId = intentId == Guid.Empty ? Guid.NewGuid() : intentId, Decision = decision, Remarks = remarks ?? ""
            }, ct);
            TempData["Success"] = r.AlreadyProcessed ? "This decision was already recorded." : $"Decision recorded. Status: {Labels.LeaveStatus((byte)r.Status)}.";
        }
        catch (OrientApiException ex) { TempData["Error"] = ex.Describe(); }
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpGet]
    public async Task<IActionResult> Attachment(Guid id, CancellationToken ct)
    {
        LeaveAttachmentFile? file;
        try { file = await admin.AttachmentAsync(id, ct); }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; return RedirectToAction(nameof(Index)); }
        if (file is null) return NotFound();
        Response.Headers.CacheControl = "no-store, private";
        Response.Headers.Pragma = "no-cache";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; sandbox";
        Response.Headers.ContentDisposition = $"inline; filename=\"{file.FileName}\"";
        return File(file.Content, file.ContentType);
    }
}
