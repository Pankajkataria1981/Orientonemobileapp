using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Models;
using Orient.Admin.Services;
using Orient.Application.Abstractions;

namespace Orient.Admin.Controllers;

/// <summary>Friendly error / status pages (no stack traces are ever shown to users). Status pages are re-executed for any verb,
/// so antiforgery validation is skipped here (these actions never change state).</summary>
[AllowAnonymous]
[IgnoreAntiforgeryToken]
public sealed class HomeController(ILogger<HomeController> logger) : Controller
{
    public IActionResult Index() => RedirectToAction("Index", "Dashboard");

    [Route("Home/Error")]
    public IActionResult Error()
    {
        var feature = HttpContext.Features.Get<IExceptionHandlerPathFeature>();
        var id = HttpContext.TraceIdentifier;
        if (feature?.Error is not null)
            logger.LogError(feature.Error, "Unhandled error {TraceId} on {Path}", id, feature.Path);
        Response.StatusCode = 500;
        var dbDown = feature?.Error is Microsoft.Data.SqlClient.SqlException or Orient.Infrastructure.Core.DatabaseUnavailableException;
        return View("Status", new StatusPageModel(500, "Something went wrong",
            (dbDown ? "The database is currently unavailable. Please try again in a few minutes." : "The request could not be completed.")
            + " Reference: " + id));
    }

    [Route("Home/Status/{code:int}")]
    public IActionResult Status(int code)
    {
        Response.StatusCode = code;
        return View("Status", code switch
        {
            403 => new StatusPageModel(403, "Access denied", "You do not have permission to open this page or record."),
            404 => new StatusPageModel(404, "Not found", "The page or record you requested does not exist or is outside your data scope."),
            400 => new StatusPageModel(400, "Bad request", "The request was not valid (for example, the form expired). Please go back and try again."),
            _ => new StatusPageModel(code, "Error " + code, "The request could not be completed.")
        });
    }
}

/// <summary>Language switch (en-IN / hi-IN) stored in the standard culture cookie.</summary>
[AllowAnonymous]
public sealed class CultureController : Controller
{
    [HttpPost]
    public IActionResult Set(string culture, string? returnUrl)
    {
        if (culture is not ("en-IN" or "hi-IN")) culture = "en-IN";
        Response.Cookies.Append(CookieRequestCultureProvider.DefaultCookieName,
            CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)),
            new CookieOptions { Expires = DateTimeOffset.UtcNow.AddYears(1), HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, IsEssential = true });
        return Url.IsLocalUrl(returnUrl) ? LocalRedirect(returnUrl!) : RedirectToAction("Index", "Dashboard");
    }
}

/// <summary>Company logo for the header and login page (stored in the evidence store, never under wwwroot).</summary>
[AllowAnonymous]
public sealed class BrandingController(BrandingService branding, IEvidenceStorage storage) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Logo(CancellationToken ct)
    {
        var p = await branding.GetAsync(ct);
        if (string.IsNullOrEmpty(p.LogoPath) || !storage.Exists(p.LogoPath)) return NotFound();
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers.CacheControl = "private, max-age=300";
        return File(storage.OpenRead(p.LogoPath), p.LogoContentType ?? "image/jpeg");
    }
}
