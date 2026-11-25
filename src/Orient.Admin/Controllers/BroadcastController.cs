using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Application.Common;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Access;
using Orient.Infrastructure.Broadcasts;

namespace Orient.Admin.Controllers;

public sealed class BroadcastIndexViewModel
{
    public IReadOnlyList<BroadcastSentItemDto> Items { get; init; } = Array.Empty<BroadcastSentItemDto>();
    public bool CanReport { get; init; }
    public bool CanCreate { get; init; }
    public bool IsAdmin { get; init; }
}

public sealed class BroadcastCreateViewModel
{
    public BroadcastMetaResponse Meta { get; init; } = new();
    public BroadcastForm Form { get; init; } = new();
    public string? Error { get; init; }
}

public sealed class BroadcastGroupsViewModel
{
    public IReadOnlyList<BroadcastGroupRow> Groups { get; init; } = Array.Empty<BroadcastGroupRow>();
    public BroadcastGroupRow? Selected { get; init; }
    public IReadOnlyList<SelectItem> Members { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectableItemDto> Candidates { get; init; } = Array.Empty<SelectableItemDto>();
    public bool IsAdmin { get; init; }
    public int Me { get; init; }
}

/// <summary>Broadcasts (design §6, §10): create (targets limited to what MetaAsync allows), sent list, report + CSV, cancel / expire, groups.</summary>
[Authorize(Policy = PortalPolicies.BroadcastAny)]
public sealed class BroadcastController(BroadcastService broadcasts, BroadcastAdminService admin, PortalActor actor) : Controller
{
    private static readonly string[] CreatePermissions = { Permissions.BroadcastCreateTeam, Permissions.BroadcastCreateDept, Permissions.BroadcastCreateAll };

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        return View(new BroadcastIndexViewModel
        {
            Items = caller.Has(Permissions.BroadcastReports) ? await broadcasts.SentAsync(caller, 200, ct) : Array.Empty<BroadcastSentItemDto>(),
            CanReport = caller.Has(Permissions.BroadcastReports), CanCreate = caller.HasAny(CreatePermissions), IsAdmin = caller.Has(Permissions.BroadcastAdmin)
        });
    }

    [HttpGet]
    public async Task<IActionResult> Create(CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        if (!caller.HasAny(CreatePermissions)) return Forbid();
        var meta = await broadcasts.MetaAsync(caller, ct);
        return View(new BroadcastCreateViewModel
        {
            Meta = meta,
            Form = new BroadcastForm { BroadcastId = Guid.NewGuid(), Priority = (byte)meta.DefaultPriority, RequireAck = meta.DefaultRequireAck, CategoryId = meta.Categories.FirstOrDefault()?.CategoryId ?? 0 }
        });
    }

    [HttpPost]
    [RequestSizeLimit(BroadcastAdminService.MaxAttachmentBytes + 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = BroadcastAdminService.MaxAttachmentBytes + 1024 * 1024)]
    public async Task<IActionResult> Create(BroadcastForm form, IFormFile? attachment, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        if (!caller.HasAny(CreatePermissions)) return Forbid();
        string? error;
        try
        {
            if (attachment is { Length: > BroadcastAdminService.MaxAttachmentBytes }) throw new ReviewException("The attachment exceeds 10 MB.");
            byte[]? bytes = null;
            if (attachment is { Length: > 0 })
            {
                using var ms = new MemoryStream();
                await attachment.CopyToAsync(ms, ct);
                bytes = ms.ToArray();
            }
            var r = await admin.CreateAsync(form, bytes, attachment?.FileName, ct);
            TempData["Success"] = r.Status == BroadcastStatus.Scheduled
                ? $"Broadcast scheduled for {r.ResolvedRecipientCount} recipient(s) at the current resolution; recipients are resolved again at send time."
                : $"Broadcast sent to {r.ResolvedRecipientCount} recipient(s). Phones receive it at their next sync / push.";
            return RedirectToAction(nameof(Report), new { id = r.BroadcastId });
        }
        catch (OrientApiException ex) { error = ex.Describe(); }
        catch (ReviewException ex) { error = ex.Message; }
        var meta = await broadcasts.MetaAsync(caller, ct);
        form.BroadcastId = Guid.NewGuid();   // the refused attempt stored nothing; a corrected submit is a new broadcast
        return View(new BroadcastCreateViewModel { Meta = meta, Form = form, Error = error });
    }

    [HttpGet]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.BroadcastReports)]
    public async Task<IActionResult> Report(Guid id, CancellationToken ct)
    {
        try { return View(await broadcasts.ReportAsync(await actor.GetAsync(ct), id, ct)); }
        catch (OrientApiException ex) when (ex.Status == 404) { return NotFound(); }
    }

    [HttpGet]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.BroadcastReports)]
    public async Task<IActionResult> ReportCsv(Guid id, CancellationToken ct)
    {
        try
        {
            var csv = await admin.ReportCsvAsync(id, ct);
            Response.Headers.CacheControl = "no-store, private";
            return File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv)).ToArray(), "text/csv; charset=utf-8", $"broadcast-{id:N}.csv");
        }
        catch (OrientApiException ex) when (ex.Status == 404) { return NotFound(); }
    }

    [HttpPost]
    public async Task<IActionResult> Cancel(Guid id, string reason, CancellationToken ct) => await ChangeAsync(id, true, reason, ct);

    [HttpPost]
    public async Task<IActionResult> Expire(Guid id, string reason, CancellationToken ct) => await ChangeAsync(id, false, reason, ct);

    private async Task<IActionResult> ChangeAsync(Guid id, bool cancel, string reason, CancellationToken ct)
    {
        try { await admin.ChangeStatusAsync(id, cancel, reason, ct); TempData["Success"] = cancel ? "Scheduled broadcast cancelled." : "Broadcast expired; it no longer appears in inboxes (unacknowledged mandatory messages stay)."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        var caller = await actor.GetAsync(ct);
        return caller.Has(Permissions.BroadcastReports) ? RedirectToAction(nameof(Report), new { id }) : RedirectToAction(nameof(Index));
    }

    // ------------------------------------------------------------------ groups
    [HttpGet]
    public async Task<IActionResult> Groups(int? id, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        if (!caller.HasAny(CreatePermissions)) return Forbid();
        var groups = await admin.GroupsAsync(ct);
        var selected = id is null ? null : groups.FirstOrDefault(g => g.GroupID == id);
        var meta = await broadcasts.MetaAsync(caller, ct);
        return View(new BroadcastGroupsViewModel
        {
            Groups = groups, Selected = selected, Members = selected is null ? Array.Empty<SelectItem>() : await admin.MembersAsync(selected.GroupID, ct),
            Candidates = meta.Employees, IsAdmin = caller.Has(Permissions.BroadcastAdmin), Me = caller.EmployeeId
        });
    }

    [HttpPost]
    public async Task<IActionResult> SaveGroup(int? id, string name, string? description, bool shared, bool organisation, CancellationToken ct)
    {
        try { id = await admin.SaveGroupAsync(id, name, description, shared, organisation, ct); TempData["Success"] = "Group saved."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Groups), new { id });
    }

    [HttpPost]
    public async Task<IActionResult> AddMembers(int id, List<int>? employeeIds, CancellationToken ct)
    {
        try { var n = await admin.AddMembersAsync(id, employeeIds ?? new List<int>(), ct); TempData["Success"] = $"{n} member(s) added."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Groups), new { id });
    }

    [HttpPost]
    public async Task<IActionResult> RemoveMember(int id, int employeeId, CancellationToken ct)
    {
        try { await admin.RemoveMemberAsync(id, employeeId, ct); TempData["Success"] = "Member removed."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Groups), new { id });
    }

    [HttpPost]
    public async Task<IActionResult> DeactivateGroup(int id, CancellationToken ct)
    {
        try { await admin.DeactivateGroupAsync(id, ct); TempData["Success"] = "Group deactivated."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Groups));
    }
}
