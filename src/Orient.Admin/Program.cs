using System.Globalization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Authorization;
using Orient.Admin.Data;
using Orient.Admin.Hubs;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Domain;
using Orient.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
var services = builder.Services;
var config = builder.Configuration;

// ---------------------------------------------------------------- shared core (DB, Argon2id, evidence, audit, settings)
services.AddOrientCore(config);
// Enterprise module services (access control, leave, salary slips, broadcasts, device security) — shared with the API (design §10).
services.AddOrientEnterpriseServices(config);
services.Configure<MapOptions>(config.GetSection(MapOptions.Section));
services.Configure<TrackingPushOptions>(config.GetSection(TrackingPushOptions.Section));
services.Configure<PortalOptions>(config.GetSection(PortalOptions.Section));
services.AddSingleton<PortalTime>();
services.AddHttpContextAccessor();
// Render Hindi (Devanagari) and other non-Latin text as characters instead of numeric entities (still HTML-encoded for safety).
services.Configure<Microsoft.Extensions.WebEncoders.WebEncoderOptions>(o =>
    o.TextEncoderSettings = new System.Text.Encodings.Web.TextEncoderSettings(System.Text.Unicode.UnicodeRanges.All));

// ---------------------------------------------------------------- portal services
services.AddScoped<ICurrentUser, CurrentUser>();
services.AddScoped<IScopeResolver, ScopeResolver>();
services.AddScoped<PortalActor>();
services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, PermissionAuthorizationHandler>();
services.AddSingleton<Db>();
services.AddScoped<PortalAudit>();
services.AddScoped<DataAccessLogger>();
services.AddScoped<AuthService>();
services.AddPortalRepositories();
services.AddPortalServices();
services.AddSingleton<LiveConnectionRegistry>();
services.AddHostedService<TrackingBroadcaster>();

// ---------------------------------------------------------------- localisation (English / Hindi)
services.AddLocalization(o => o.ResourcesPath = "Resources");
var cultures = new[] { new CultureInfo("en-IN"), new CultureInfo("hi-IN") };
services.Configure<RequestLocalizationOptions>(o =>
{
    o.DefaultRequestCulture = new RequestCulture("en-IN");
    o.SupportedCultures = cultures;
    o.SupportedUICultures = cultures;
    o.RequestCultureProviders = new List<IRequestCultureProvider> { new CookieRequestCultureProvider() };
});

// ---------------------------------------------------------------- authentication (cookie) + authorization (perm:{code})
var sessionMinutes = Math.Clamp(config.GetValue("Portal:SessionMinutes", 30), 5, 480);
services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.Cookie.Name = "__Host-OrientAdmin";
        o.Cookie.HttpOnly = true;
        o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        o.Cookie.SameSite = SameSiteMode.Strict;
        o.Cookie.Path = "/";
        o.ExpireTimeSpan = TimeSpan.FromMinutes(sessionMinutes);
        o.SlidingExpiration = true;
        o.LoginPath = "/Account/Login";
        o.LogoutPath = "/Account/Logout";
        o.AccessDeniedPath = "/Home/Status/403";
        o.Events = new CookieAuthenticationEvents
        {
            // Re-check the security stamp / active / portal flag every 5 minutes and refresh roles + permissions.
            OnValidatePrincipal = async ctx =>
            {
                const string key = ".orient.validated";
                var last = ctx.Properties.Items.TryGetValue(key, out var s) && long.TryParse(s, out var ticks) ? new DateTime(ticks, DateTimeKind.Utc) : DateTime.MinValue;
                if (DateTime.UtcNow - last < TimeSpan.FromMinutes(5)) return;
                var auth = ctx.HttpContext.RequestServices.GetRequiredService<AuthService>();
                var fresh = await auth.RevalidateAsync(ctx.Principal!, ctx.HttpContext.RequestAborted);
                if (fresh is null)
                {
                    ctx.RejectPrincipal();
                    await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    return;
                }
                ctx.ReplacePrincipal(fresh);
                ctx.Properties.Items[key] = DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);
                ctx.ShouldRenew = true;
            },
            OnRedirectToLogin = ctx =>
            {
                if (IsApiRequest(ctx.Request)) { ctx.Response.StatusCode = 401; return Task.CompletedTask; }
                ctx.Response.Redirect(ctx.RedirectUri);
                return Task.CompletedTask;
            },
            OnRedirectToAccessDenied = async ctx =>
            {
                await PortalDenialAudit.WriteAsync(ctx.HttpContext);   // design §2: denied requests are audited (AppAuditEvent Denied)
                if (IsApiRequest(ctx.Request)) { ctx.Response.StatusCode = 403; return; }
                ctx.Response.Redirect(ctx.RedirectUri);
            }
        };
    });

// Design §1.4: policies perm:{code} are evaluated against the CURRENT DB permissions (PermissionAuthorizationHandler →
// IPermissionResolver), not against the cookie claims.
services.AddAuthorization(o =>
{
    PortalPolicies.Register(o);
    o.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
});

services.AddAntiforgery(o =>
{
    o.Cookie.Name = "__Host-OrientAdmin-AF";
    o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.HeaderName = "X-CSRF-TOKEN";
});

services.AddControllersWithViews(o =>
    {
        o.Filters.Add(new AutoValidateAntiforgeryTokenAttribute());
        o.Filters.Add(new AuthorizeFilter());
        o.Filters.Add<MustChangePasswordFilter>();
    })
    .AddViewLocalization()
    .AddDataAnnotationsLocalization(o => o.DataAnnotationLocalizerProvider = (_, f) => f.Create(typeof(Orient.Admin.SharedResource)));

services.AddSignalR(o =>
{
    o.EnableDetailedErrors = false;
    o.KeepAliveInterval = TimeSpan.FromSeconds(15);
});

services.AddHsts(o => { o.MaxAge = TimeSpan.FromDays(365); o.IncludeSubDomains = true; });
services.Configure<ForwardedHeadersOptions>(o => Orient.Hosting.ProxyTrust.Configure(o, builder.Configuration)); // L-03

// Security review M-05: throttle credential endpoints per client IP (password spraying / Argon2 CPU exhaustion).
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("portal-auth", ctx => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
        {
            PermitLimit = builder.Configuration.GetValue("RateLimiting:PortalAuthPermitPerMinute", 10),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));
});

var app = builder.Build();

// ---------------------------------------------------------------- pipeline
app.UseForwardedHeaders();
Orient.Hosting.ProxyTrust.UseUntrustedProxyWarning(app);
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");   // never show stack traces to users
    app.UseHsts();
}
else
{
    app.UseExceptionHandler("/Home/Error");   // same friendly page in development; details go to the log
}
app.UseStatusCodePagesWithReExecute("/Home/Status/{0}");
app.UseMiddleware<SecurityHeadersMiddleware>();
app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRequestLocalization();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseMiddleware<PortalAccessMiddleware>();   // current permissions + scope for this request (IPermissionResolver)
app.UseAuthorization();

app.MapHub<TrackingHub>("/hubs/tracking");
app.MapControllerRoute(name: "default", pattern: "{controller=Dashboard}/{action=Index}/{id?}");

app.Run();

static bool IsApiRequest(HttpRequest r) =>
    r.Path.StartsWithSegments("/hubs")
    || r.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase)
    || string.Equals(r.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase);
