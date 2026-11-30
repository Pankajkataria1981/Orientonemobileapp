using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Services;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class FuelWorkflowStepRow
{
    public int StepId { get; init; }
    public string Code { get; init; } = "";
    public string Name { get; init; } = "";
    public bool CanDisable { get; init; }
    public bool DefaultEnabled { get; init; }
    public bool DefaultRequired { get; init; }
    public int DefaultSortOrder { get; init; }
    public bool? Enabled { get; init; }
    public bool? Required { get; init; }
    public int? SortOrder { get; init; }
}

public sealed class FuelWorkflowIndexViewModel
{
    public string ScopeType { get; init; } = "Global";
    public int? ScopeId { get; init; }
    public IReadOnlyList<SelectItem> Roles { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<FuelWorkflowStepRow> Steps { get; init; } = Array.Empty<FuelWorkflowStepRow>();
}

public sealed class FuelWorkflowStepInput
{
    public int StepId { get; set; }
    public string? Enabled { get; set; }   // "", "true", "false"
    public string? Required { get; set; }
    public int? SortOrder { get; set; }
}

public sealed class FuelWorkflowSaveForm
{
    public string ScopeType { get; set; } = "Global";
    public int? ScopeId { get; set; }
    public List<FuelWorkflowStepInput> Steps { get; set; } = new();
}

[Authorize(Policy = Permissions.PolicyPrefix + Permissions.FuelWorkflowManage)]
public sealed class FuelWorkflowController(FuelWorkflowRepository repo, FuelWorkflowService service, LookupRepository lookups) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(string scopeType = "Global", int? scopeId = null, CancellationToken ct = default) =>
        View(await BuildAsync(scopeType, scopeId, ct));

    [HttpPost]
    public async Task<IActionResult> Save(FuelWorkflowSaveForm form, CancellationToken ct)
    {
        var scopeId = form.ScopeType == "Global" ? null : form.ScopeId;
        if (ModelState.IsValid)
        {
            try
            {
                var steps = form.Steps.Select(s => new FuelStepInput(s.StepId, ParseTri(s.Enabled), ParseTri(s.Required), s.SortOrder)).ToList();
                await service.SaveAsync(form.ScopeType, scopeId, steps, ct);
                TempData["Success"] = "Fuel workflow saved. Phones pick it up at their next sync.";
                return RedirectToAction(nameof(Index), new { scopeType = form.ScopeType, scopeId });
            }
            catch (ReviewException ex) { ModelState.AddModelError("", ex.Message); }
        }
        return View("Index", await BuildAsync(form.ScopeType, scopeId, ct));
    }

    private static bool? ParseTri(string? s) => string.IsNullOrEmpty(s) ? null : s == "true";

    private async Task<FuelWorkflowIndexViewModel> BuildAsync(string scopeType, int? scopeId, CancellationToken ct)
    {
        if (scopeType is not ("Global" or "Role" or "User")) scopeType = "Global";
        if (scopeType == "Global") scopeId = null;

        var catalog = await repo.CatalogAsync(ct);
        var overrides = (scopeType == "Global" || scopeId is not null)
            ? (await repo.OverridesAsync(scopeType, scopeId, ct)).ToDictionary(o => o.StepID)
            : new Dictionary<int, FuelStepOverride>();

        var steps = catalog.Select(c =>
        {
            overrides.TryGetValue(c.StepID, out var o);
            return new FuelWorkflowStepRow
            {
                StepId = c.StepID, Code = c.StepCode, Name = c.DisplayName, CanDisable = c.CanDisable,
                DefaultEnabled = c.DefaultEnabled, DefaultRequired = c.DefaultRequired, DefaultSortOrder = c.DefaultSortOrder,
                Enabled = o?.Enabled, Required = o?.Required, SortOrder = o?.SortOrder
            };
        }).ToList();

        return new FuelWorkflowIndexViewModel
        {
            ScopeType = scopeType, ScopeId = scopeId,
            Roles = await lookups.RolesAsync(ct), Employees = await lookups.EmployeesAsync(ct: ct),
            Steps = steps
        };
    }
}
