using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class ReportRunViewModel
{
    public ReportDefinition Definition { get; init; } = null!;
    public ReportParams Params { get; init; } = new();
    public ReportTable? Table { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
    public IReadOnlyList<SelectItem> Vehicles { get; init; } = Array.Empty<SelectItem>();
    public const int DisplayLimit = 1000;
}

/// <summary>Reports &amp; analytics with CSV / Excel (ClosedXML) / PDF (MigraDoc) export. Exports require report.export and are audited.</summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.ReportView)]
public sealed class ReportsController(ReportService reports, ExportService export, LookupRepository lookups, IScopeResolver scopes, DataAccessLogger accessLog) : Controller
{
    [HttpGet]
    public IActionResult Index() => View(ReportService.Catalogue);

    [HttpGet]
    public async Task<IActionResult> Run(string key, [FromQuery] ReportParams p, CancellationToken ct)
    {
        var def = ReportService.Find(key);
        if (def is null) return NotFound();
        if (p.EmployeeId is not null && !await scopes.CanAccessEmployeeAsync(p.EmployeeId.Value, ct)) return Forbid();
        ReportTable? table = null;
        string? error = null;
        var run = !def.Inputs.HasFlag(ReportInputs.EmployeeRequired) && !def.Inputs.HasFlag(ReportInputs.VehicleRequired)
                  || Request.Query.ContainsKey("run");
        if (run)
        {
            try
            {
                table = await reports.RunAsync(def, p, await scopes.GetAsync(ct), ct);
                await accessLog.LogAsync("Report", p.EmployeeId, "Report", def.Key, $"rows={table.Rows.Count}; {p.Describe()}", ct);
            }
            catch (ReviewException ex) { error = ex.Message; }
        }
        return View(new ReportRunViewModel
        {
            Definition = def, Params = p, Table = table, Error = error,
            Departments = await lookups.DepartmentsAsync(ct: ct), Employees = await lookups.EmployeesAsync(p.DepartmentId, activeOnly: false, ct: ct),
            Vehicles = await lookups.VehiclesAsync(ct)
        });
    }

    [HttpGet]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.ReportExport)]
    public async Task<IActionResult> Export(string key, string format, [FromQuery] ReportParams p, CancellationToken ct)
    {
        var def = ReportService.Find(key);
        if (def is null || !ExportService.TryParse(format, out var fmt)) return NotFound();
        if (p.EmployeeId is not null && !await scopes.CanAccessEmployeeAsync(p.EmployeeId.Value, ct)) return Forbid();
        try
        {
            var table = await reports.RunAsync(def, p, await scopes.GetAsync(ct), ct);
            var file = await export.ExportAsync(table, fmt, def.Key, p.EmployeeId, p.Describe(), ct);
            return File(file.Content, file.ContentType, file.FileName);
        }
        catch (ReviewException ex)
        {
            TempData["Error"] = ex.Message;
            return RedirectToAction(nameof(Run), new { key });
        }
    }
}
