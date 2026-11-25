using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Application.Common;
using Orient.Domain;
using Orient.Infrastructure.SalarySlips;

namespace Orient.Admin.Controllers;

public sealed class SalarySlipIndexViewModel
{
    public bool StorageConfigured { get; init; }
    public bool ImportFolderConfigured { get; init; }
    public long MaxFileBytes { get; init; }
    public IReadOnlyList<ImportBatchRow> Batches { get; init; } = Array.Empty<ImportBatchRow>();
    public PagedList<SlipRow>? Slips { get; init; }
    public int? EmployeeId { get; init; }
    public int? Year { get; init; }
    public int? Month { get; init; }
    public byte? Status { get; init; }
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
}

public sealed class SalarySlipBatchViewModel
{
    public ImportBatchRow Batch { get; init; } = new();
    public IReadOnlyList<ImportItemRow> Items { get; init; } = Array.Empty<ImportItemRow>();
}

public sealed class SalarySlipMappingViewModel
{
    public PagedList<SlipMappingRow> Rows { get; init; } = new();
    public string? Search { get; init; }
    public int? DepartmentId { get; init; }
    public bool UnmappedOnly { get; init; }
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
}

public sealed class SalarySlipMissingViewModel
{
    public int Year { get; init; }
    public int Month { get; init; }
    public int? DepartmentId { get; init; }
    public IReadOnlyList<MissingSalarySlipRow> Rows { get; init; } = Array.Empty<MissingSalarySlipRow>();
    public IReadOnlyList<SelectItem> Departments { get; init; } = Array.Empty<SelectItem>();
    public string? Error { get; init; }
}

public sealed class SalarySlipAuditViewModel
{
    public string Kind { get; init; } = "access";
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public int? EmployeeId { get; init; }
    public string? Result { get; init; }
    public PagedList<VerificationAuditRow>? Verification { get; init; }
    public PagedList<SlipAccessAuditRow>? Access { get; init; }
    public IReadOnlyList<SelectItem> Employees { get; init; } = Array.Empty<SelectItem>();
}

/// <summary>Salary slips (design §5, §10): import (zip / server folder) with per-file report, list, missing slips, card/DOB mapping, audits.</summary>
[Authorize(Policy = PortalPolicies.SalarySlipAny)]
public sealed class SalarySlipController(SalarySlipAdminService admin, SalarySlipImportService import, SalarySlipFileStore files, PortalActor actor,
    LookupRepository lookups, PortalTime time) : Controller
{
    /// <summary>Upload limit of one zip (also limited by web.config maxAllowedContentLength = 220 MB).</summary>
    public const long MaxZipBytes = 200L * 1024 * 1024;

    [HttpGet]
    public async Task<IActionResult> Index(int? employeeId, int? year, int? month, byte? status, [FromQuery] ListQuery q, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        return View(new SalarySlipIndexViewModel
        {
            StorageConfigured = files.IsConfigured, ImportFolderConfigured = !string.IsNullOrWhiteSpace(files.ImportPath), MaxFileBytes = files.MaxFileBytes,
            Batches = await admin.BatchesAsync(20, ct),
            Slips = caller.Has(Permissions.SalarySlipAdmin) ? await admin.SlipsAsync(employeeId, year, month, status, q, ct) : null,
            EmployeeId = employeeId, Year = year, Month = month, Status = status,
            Employees = caller.Has(Permissions.SalarySlipAdmin) ? await lookups.EmployeesAsync(activeOnly: false, ct: ct) : Array.Empty<SelectItem>()
        });
    }

    [HttpPost]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.SalarySlipImport)]
    [RequestSizeLimit(MaxZipBytes + 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxZipBytes + 1024 * 1024)]
    public async Task<IActionResult> ImportZip(IFormFile? file, CancellationToken ct)
    {
        try
        {
            if (file is null || file.Length == 0) throw new ReviewException("Choose a .zip file.");
            if (file.Length > MaxZipBytes) throw new ReviewException($"The zip file is larger than {MaxZipBytes / (1024 * 1024)} MB.");
            await using var s = file.OpenReadStream();
            var head = new byte[4];
            if (await s.ReadAsync(head, ct) < 4 || head[0] != 0x50 || head[1] != 0x4B || head[2] != 0x03 || head[3] != 0x04)
                throw new ReviewException("The file is not a zip archive.");
            s.Position = 0;
            var r = await import.ImportZipAsync(await actor.GetAsync(ct), s, "zip upload " + Path.GetFileName(file.FileName), ct);
            TempData["Success"] = $"Import finished: {r.Total} file(s) — {r.Imported} imported, {r.Replaced} replaced, {r.Duplicates} duplicate, {r.Unmapped} unmapped card, {r.Invalid} invalid.";
            return RedirectToAction(nameof(Batch), new { id = r.BatchId });
        }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        catch (OrientApiException ex) { TempData["Error"] = ex.Describe(); }
        catch (InvalidDataException) { TempData["Error"] = "The zip archive is damaged or not supported."; }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.SalarySlipImport)]
    public async Task<IActionResult> ImportFolder(string? subFolder, CancellationToken ct)
    {
        try
        {
            var r = await import.ImportFolderAsync(await actor.GetAsync(ct), subFolder, ct);
            TempData["Success"] = $"Import finished: {r.Total} file(s) — {r.Imported} imported, {r.Replaced} replaced, {r.Duplicates} duplicate, {r.Unmapped} unmapped card, {r.Invalid} invalid. Source files were not deleted.";
            return RedirectToAction(nameof(Batch), new { id = r.BatchId });
        }
        catch (OrientApiException ex) { TempData["Error"] = ex.Describe(); }
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> Batch(int id, CancellationToken ct)
    {
        var (batch, items) = await admin.BatchAsync(id, ct);
        return batch is null ? NotFound() : View(new SalarySlipBatchViewModel { Batch = batch, Items = items });
    }

    [HttpGet]
    public async Task<IActionResult> Missing(int? year, int? month, int? departmentId, CancellationToken ct)
    {
        var prev = time.Today.AddMonths(-1);
        var y = year ?? prev.Year;
        var m = month ?? prev.Month;
        IReadOnlyList<MissingSalarySlipRow> rows = Array.Empty<MissingSalarySlipRow>();
        string? error = null;
        try { rows = await import.MissingAsync(await actor.GetAsync(ct), y, m, departmentId, ct); }
        catch (OrientApiException ex) { error = ex.Describe(); }
        return View(new SalarySlipMissingViewModel { Year = y, Month = m, DepartmentId = departmentId, Rows = rows, Error = error, Departments = await lookups.DepartmentsAsync(ct: ct) });
    }

    // ------------------------------------------------------------------ salaryslip.admin
    [HttpGet]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.SalarySlipAdmin)]
    public async Task<IActionResult> Mapping(string? search, int? departmentId, bool unmappedOnly, [FromQuery] ListQuery q, CancellationToken ct) =>
        View(new SalarySlipMappingViewModel
        {
            Rows = await admin.MappingAsync(search, departmentId, unmappedOnly, q, ct), Search = search, DepartmentId = departmentId, UnmappedOnly = unmappedOnly,
            Departments = await lookups.DepartmentsAsync(ct: ct)
        });

    [HttpPost]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.SalarySlipAdmin)]
    public async Task<IActionResult> SetMapping(int employeeId, string? cardNumber, bool changeCard, DateTime? dateOfBirth, bool changeDob, string reason,
        string? returnSearch, CancellationToken ct)
    {
        try { await admin.SetMappingAsync(employeeId, cardNumber, changeCard, dateOfBirth, changeDob, reason, ct); TempData["Success"] = "Salary-slip identity data saved (values are not written to the audit log)."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Mapping), new { search = returnSearch });
    }

    [HttpGet]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.SalarySlipAdmin)]
    public async Task<IActionResult> Pdf(int id, bool download, CancellationToken ct)
    {
        try
        {
            var f = await admin.AdminFileAsync(id, download, ct);
            Response.Headers.CacheControl = "no-store, private";
            Response.Headers.Pragma = "no-cache";
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            Response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
            Response.Headers.ContentDisposition = $"{(download ? "attachment" : "inline")}; filename=\"{f.FileName}\"";
            return File(f.Content, "application/pdf");
        }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; return RedirectToAction(nameof(Index)); }
    }

    [HttpGet]
    [Authorize(Policy = Permissions.PolicyPrefix + Permissions.SalarySlipAdmin)]
    public async Task<IActionResult> Audit(string? kind, DateTime? from, DateTime? to, int? employeeId, string? result, [FromQuery] ListQuery q, CancellationToken ct)
    {
        kind = kind == "verification" ? "verification" : "access";
        var toLocal = (to ?? time.Today).Date;
        var fromLocal = (from ?? toLocal.AddDays(-30)).Date;
        var (fu, tu) = time.DayRangeUtc(fromLocal, toLocal);
        return View(new SalarySlipAuditViewModel
        {
            Kind = kind, From = fromLocal, To = toLocal, EmployeeId = employeeId, Result = result,
            Verification = kind == "verification" ? await admin.VerificationAuditAsync(employeeId, fu, tu, result, q, ct) : null,
            Access = kind == "access" ? await admin.AccessAuditAsync(employeeId, fu, tu, result, q, ct) : null,
            Employees = await lookups.EmployeesAsync(activeOnly: false, ct: ct)
        });
    }
}
