using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Services;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class CompanyViewModel
{
    public CompanyForm Form { get; init; } = new();
    public CompanyProfile Profile { get; init; } = new();
}

[Authorize(Policy = Permissions.PolicyPrefix + Permissions.CompanyManage)]
public sealed class CompanyController(BrandingService branding, BrandingAdminService service) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        branding.Invalidate();
        var p = await branding.GetAsync(ct);
        return View(new CompanyViewModel
        {
            Profile = p,
            Form = new CompanyForm
            {
                CompanyName = p.CompanyName, CompanyNameHindi = p.CompanyNameHindi, Tagline = p.Tagline, Address = p.Address, Phone = p.Phone,
                Email = p.Email, Website = p.Website, SupportContact = p.SupportContact
            }
        });
    }

    [HttpPost]
    public async Task<IActionResult> Save(CompanyForm form, CancellationToken ct)
    {
        if (!ModelState.IsValid) return View("Index", new CompanyViewModel { Form = form, Profile = await branding.GetAsync(ct) });
        await service.SaveProfileAsync(form, ct);
        TempData["Success"] = "Company profile saved. The app picks it up at its next settings sync.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [RequestSizeLimit(5 * 1024 * 1024)]
    public async Task<IActionResult> Logo(IFormFile? logo, CancellationToken ct)
    {
        try { await service.SaveLogoAsync(logo, ct); TempData["Success"] = "Logo validated, re-encoded and saved."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Index));
    }
}

/// <summary>Signed APK releases served to phones by the API (api/v1/app/latest).</summary>
[Authorize(Policy = Permissions.PolicyPrefix + Permissions.AppReleaseManage)]
public sealed class AppReleaseController(BrandingAdminService service) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewData["Releases"] = await service.ReleasesAsync(ct);
        return View(new ReleaseForm());
    }

    [HttpPost]
    [RequestSizeLimit(220L * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 220L * 1024 * 1024)]
    public async Task<IActionResult> Upload(ReleaseForm form, IFormFile? apk, CancellationToken ct)
    {
        if (ModelState.IsValid)
        {
            try
            {
                await service.UploadReleaseAsync(form, apk, ct);
                TempData["Success"] = $"Release {form.VersionName} ({form.VersionCode}) uploaded{(form.PublishNow ? " and published" : "")}.";
                return RedirectToAction(nameof(Index));
            }
            catch (ReviewException ex) { ModelState.AddModelError("", ex.Message); }
        }
        ViewData["Releases"] = await service.ReleasesAsync(ct);
        return View("Index", form);
    }

    [HttpPost]
    public async Task<IActionResult> Publish(int id, bool publish, CancellationToken ct)
    {
        try { await service.SetPublishedAsync(id, publish, ct); TempData["Success"] = publish ? "Release published." : "Release withdrawn."; }
        catch (ReviewException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Index));
    }
}
