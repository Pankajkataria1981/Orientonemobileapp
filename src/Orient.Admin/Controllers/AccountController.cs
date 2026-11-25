using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orient.Admin.Data;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Application.Abstractions;
using Orient.Domain;

namespace Orient.Admin.Controllers;

public sealed class LoginModel
{
    [Required, StringLength(30), Display(Name = "Employee code")]
    public string EmployeeCode { get; set; } = "";
    [Required, DataType(DataType.Password), StringLength(128)]
    public string Password { get; set; } = "";
    public string? ReturnUrl { get; set; }
}

public sealed class ChangePasswordModel
{
    [Required, DataType(DataType.Password), Display(Name = "Current password")]
    public string CurrentPassword { get; set; } = "";
    [Required, DataType(DataType.Password), Display(Name = "New password"), StringLength(128)]
    public string NewPassword { get; set; } = "";
    [Required, DataType(DataType.Password), Display(Name = "Confirm new password"), Compare(nameof(NewPassword), ErrorMessage = "The passwords do not match.")]
    public string ConfirmPassword { get; set; } = "";
    public int MinLength { get; set; } = 8;
    public bool Forced { get; set; }
}

/// <summary>Sign-in / sign-out / forced password change. Anonymous only for the login form itself.</summary>
public sealed class AccountController(AuthService auth, AccountRepository accounts, ICurrentUser me, ISettingsProvider settings) : Controller
{
    [AllowAnonymous, HttpGet]
    public IActionResult Login(string? returnUrl = null)
    {
        if (User.Identity?.IsAuthenticated == true) return RedirectToAction("Index", "Dashboard");
        return View(new LoginModel { ReturnUrl = returnUrl });
    }

    [AllowAnonymous, HttpPost, Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("portal-auth")]
    public async Task<IActionResult> Login(LoginModel model, CancellationToken ct)
    {
        if (!ModelState.IsValid) return View(model);
        var outcome = await auth.LoginAsync(model.EmployeeCode, model.Password, me.IpAddress, me.UserAgent, ct);
        if (!outcome.Success)
        {
            ModelState.AddModelError("", outcome.Error ?? "Sign-in failed.");
            model.Password = "";
            return View(model);
        }

        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, outcome.Principal!, AuthService.CookieProperties());
        if (outcome.MustChangePassword) return RedirectToAction(nameof(ChangePassword));
        return Url.IsLocalUrl(model.ReturnUrl) ? LocalRedirect(model.ReturnUrl!) : RedirectToAction("Index", "Dashboard");
    }

    [HttpPost]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        if (me.IsAuthenticated) await auth.LogoutAuditAsync(me.EmployeeId, me.EmployeeCode, ct);
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        TempData["Success"] = "You have been signed out.";
        return RedirectToAction(nameof(Login));
    }

    [HttpGet]
    public async Task<IActionResult> ChangePassword(CancellationToken ct) =>
        View(new ChangePasswordModel
        {
            MinLength = Math.Max(8, await settings.GetIntAsync(SettingKeys.PasswordMinLength, 8, me.EmployeeId, ct)),
            Forced = User.HasClaim(PortalClaims.MustChangePassword, "1")
        });

    [HttpPost, Microsoft.AspNetCore.RateLimiting.EnableRateLimiting("portal-auth")]
    public async Task<IActionResult> ChangePassword(ChangePasswordModel model, CancellationToken ct)
    {
        model.MinLength = Math.Max(8, await settings.GetIntAsync(SettingKeys.PasswordMinLength, 8, me.EmployeeId, ct));
        model.Forced = User.HasClaim(PortalClaims.MustChangePassword, "1");
        if (!ModelState.IsValid) return View(model);
        if (model.NewPassword == model.CurrentPassword)
        {
            ModelState.AddModelError(nameof(model.NewPassword), "The new password must be different from the current password.");
            return View(model);
        }

        var (ok, errors) = await auth.ChangePasswordAsync(me.EmployeeId, model.CurrentPassword, model.NewPassword, ct, me.IpAddress, me.UserAgent);
        if (!ok)
        {
            foreach (var e in errors) ModelState.AddModelError("", e);
            return View(model);
        }

        // Re-issue the cookie with the new security stamp and without the must-change flag.
        var row = await accounts.GetByIdAsync(me.EmployeeId, ct);
        var principal = await auth.BuildPrincipalAsync(row!, false, ct);
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, AuthService.CookieProperties());
        TempData["Success"] = "Your password has been changed.";
        return RedirectToAction("Index", "Dashboard");
    }
}
