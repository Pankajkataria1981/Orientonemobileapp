using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Services;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class VisitMastersViewModel
{
    public IReadOnlyList<MasterItemForm> Types { get; init; } = Array.Empty<MasterItemForm>();
    public IReadOnlyList<MasterItemForm> Purposes { get; init; } = Array.Empty<MasterItemForm>();
    public PagedList<PartyForm> Parties { get; init; } = new();
    public string? Search { get; init; }
    public string Tab { get; init; } = "types";
}

public sealed class MasterItemEditViewModel
{
    public string Kind { get; init; } = "type";
    public MasterItemForm Form { get; init; } = new();
}

public sealed class PartyEditViewModel
{
    public PartyForm Form { get; init; } = new();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public MapOptions Map { get; init; } = new();
}

/// <summary>Visit masters: visit types, purposes and the party (customer / vendor / site) master.</summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.VisitPlan)]
public sealed class VisitMastersController(MasterRepository repo, MasterService service, LookupRepository lookups, IOptions<MapOptions> map) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(string? tab, string? search, [FromQuery] ListQuery q, CancellationToken ct) =>
        View(new VisitMastersViewModel
        {
            Types = await repo.ItemsAsync("type", ct), Purposes = await repo.ItemsAsync("purpose", ct),
            Parties = await repo.PartiesAsync(search, q, ct), Search = search, Tab = tab ?? (search is null && q.Page == 1 ? "types" : "parties")
        });

    [HttpGet]
    public async Task<IActionResult> EditItem(string kind, int? id, CancellationToken ct)
    {
        kind = kind == "purpose" ? "purpose" : "type";
        var form = id is null ? new MasterItemForm() : await repo.ItemAsync(kind, id.Value, ct);
        if (form is null) return NotFound();
        return View(new MasterItemEditViewModel { Kind = kind, Form = form });
    }

    [HttpPost]
    public async Task<IActionResult> SaveItem(string kind, MasterItemForm form, CancellationToken ct)
    {
        kind = kind == "purpose" ? "purpose" : "type";
        if (!ModelState.IsValid) return View("EditItem", new MasterItemEditViewModel { Kind = kind, Form = form });
        try { await service.SaveItemAsync(kind, form, ct); }
        catch (ReviewException ex) { ModelState.AddModelError("", ex.Message); return View("EditItem", new MasterItemEditViewModel { Kind = kind, Form = form }); }
        TempData["Success"] = "Saved.";
        return RedirectToAction(nameof(Index), new { tab = kind == "purpose" ? "purposes" : "types" });
    }

    [HttpGet]
    public async Task<IActionResult> EditParty(int? id, CancellationToken ct)
    {
        var form = id is null ? new PartyForm() : await repo.PartyAsync(id.Value, ct);
        if (form is null) return NotFound();
        return View(new PartyEditViewModel { Form = form, Departments = await lookups.DepartmentsAsync(ct: ct), Map = map.Value });
    }

    [HttpPost]
    public async Task<IActionResult> SaveParty(PartyForm form, CancellationToken ct)
    {
        if (ModelState.IsValid)
        {
            try
            {
                await service.SavePartyAsync(form, ct);
                TempData["Success"] = "Party saved.";
                return RedirectToAction(nameof(Index), new { tab = "parties" });
            }
            catch (ReviewException ex) { ModelState.AddModelError("", ex.Message); }
        }
        return View("EditParty", new PartyEditViewModel { Form = form, Departments = await lookups.DepartmentsAsync(ct: ct), Map = map.Value });
    }
}
