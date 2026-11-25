using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Orient.API.Hosting;
using Orient.Contracts;
using Orient.Contracts.Auth;
using Orient.Infrastructure.Services;

namespace Orient.API.Controllers;

[ApiController]
[Produces("application/json")]
public sealed class AuthController(AuthService auth) : ControllerBase
{
    /// <summary>Mobile login (device registration, lockout, forced password change). Failures are ProblemDetails with extensions.code and loginResult.</summary>
    [HttpPost(ApiRoutes.Auth.Login), AllowAnonymous, EnableRateLimiting(RateLimitSettings.AuthPolicy)]
    public Task<LoginResponse> Login([FromBody] LoginRequest request, CancellationToken ct) => auth.LoginAsync(request, HttpContext.RequestInfo(), ct);

    /// <summary>Rotates the refresh token (reuse of an old token revokes the whole family ⇒ 401 TOKEN_REUSE_DETECTED).</summary>
    [HttpPost(ApiRoutes.Auth.Refresh), AllowAnonymous, EnableRateLimiting(RateLimitSettings.SessionPolicy)]
    public Task<LoginResponse> Refresh([FromBody] RefreshRequest request, CancellationToken ct) => auth.RefreshAsync(request, HttpContext.RequestInfo(), ct);

    /// <summary>Revokes the given refresh token family and (when authenticated) every token of the current session.</summary>
    [HttpPost(ApiRoutes.Auth.Logout), AllowAnonymous, EnableRateLimiting(RateLimitSettings.SessionPolicy)]
    public async Task<IActionResult> Logout([FromBody] LogoutRequest? request, CancellationToken ct)
    {
        await auth.LogoutAsync(request, User.Identity?.IsAuthenticated == true ? HttpContext.Caller() : null, HttpContext.RequestInfo(), ct);
        return NoContent();
    }

    [HttpPost(ApiRoutes.Auth.ChangePassword), Authorize, AllowDuringPasswordChange, EnableRateLimiting(RateLimitSettings.PasswordPolicy)]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request, CancellationToken ct)
    {
        await auth.ChangePasswordAsync(HttpContext.Caller(), request, ct);
        return NoContent();
    }

    /// <summary>Always 202 with the same message (no account enumeration). Creates an AppPasswordResetRequest for an administrator.</summary>
    [HttpPost(ApiRoutes.Auth.ForgotPassword), AllowAnonymous, EnableRateLimiting(RateLimitSettings.AuthPolicy)]
    public async Task<IActionResult> ForgotPassword([FromBody] ForgotPasswordRequest request, CancellationToken ct)
    {
        await auth.ForgotPasswordAsync(request, HttpContext.RequestInfo(), ct);
        return Accepted(new { message = "If the employee code is registered, your administrator will contact you to reset the password." });
    }

    [HttpPost(ApiRoutes.Auth.RegisterDevice), Authorize, AllowDuringPasswordChange]
    public Task<RegisterDeviceResponse> RegisterDevice([FromBody] RegisterDeviceRequest request, CancellationToken ct) =>
        auth.RegisterDeviceAsync(HttpContext.Caller(), request, ct);

    [HttpGet(ApiRoutes.Auth.Me), Authorize, AllowDuringPasswordChange]
    public Task<EmployeeProfileDto> Me(CancellationToken ct) => auth.MeAsync(HttpContext.Caller(), ct);
}
