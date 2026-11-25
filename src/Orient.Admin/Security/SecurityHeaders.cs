using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using Orient.Admin.Infrastructure;

namespace Orient.Admin.Security;

/// <summary>
/// Adds security headers to every response. CSP: scripts only from self (no inline script anywhere in the portal),
/// images from self + data/blob + the configured tile host, connections to self (+ ws/wss for SignalR), no framing.
/// 'unsafe-inline' is allowed for styles only (Leaflet/markercluster write inline style attributes).
/// </summary>
public sealed class SecurityHeadersMiddleware(RequestDelegate next, IOptions<MapOptions> map)
{
    private readonly string _csp = BuildCsp(map.Value);

    private static string BuildCsp(MapOptions map)
    {
        var tile = map.TileOrigin();
        return string.Join("; ",
            "default-src 'self'",
            "script-src 'self'",
            "style-src 'self' 'unsafe-inline'",
            $"img-src 'self' data: blob:{(tile is null ? "" : " " + tile)}",
            "font-src 'self'",
            "connect-src 'self' wss: ws:",
            "object-src 'none'",
            "base-uri 'self'",
            "form-action 'self'",
            "frame-ancestors 'none'");
    }

    public Task InvokeAsync(HttpContext context)
    {
        context.Response.OnStarting(() =>
        {
            var h = context.Response.Headers;
            h["Content-Security-Policy"] = _csp;
            h["X-Content-Type-Options"] = "nosniff";
            h["X-Frame-Options"] = "DENY";
            h["Referrer-Policy"] = "strict-origin-when-cross-origin";
            h["Permissions-Policy"] = "geolocation=(), camera=(), microphone=(), payment=()";
            h["Cross-Origin-Opener-Policy"] = "same-origin";
            if (!context.Request.Path.StartsWithSegments("/lib") && !context.Request.Path.StartsWithSegments("/css")
                && !context.Request.Path.StartsWithSegments("/js") && !context.Request.Path.StartsWithSegments("/img"))
            {
                h.CacheControl = "no-store, no-cache";
                h.Pragma = "no-cache";
            }
            return Task.CompletedTask;
        });
        return next(context);
    }
}

/// <summary>
/// While MustChangePassword (or an expired password) is pending, every page except the account pages redirects
/// to the change-password form.
/// </summary>
public sealed class MustChangePasswordFilter : IAsyncActionFilter
{
    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var user = context.HttpContext.User;
        if (user.Identity?.IsAuthenticated == true && user.HasClaim(PortalClaims.MustChangePassword, "1"))
        {
            var controller = context.RouteData.Values["controller"]?.ToString();
            if (!string.Equals(controller, "Account", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(controller, "Home", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(controller, "Branding", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(controller, "Culture", StringComparison.OrdinalIgnoreCase))
            {
                context.Result = new RedirectToActionResult("ChangePassword", "Account", null);
                return Task.CompletedTask;
            }
        }
        return next();
    }
}
