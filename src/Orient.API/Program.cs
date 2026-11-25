using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Orient.API.Hosting;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure;
using Orient.Infrastructure.Logging;
using Orient.Infrastructure.Security;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------- Logging: JSON console + rolling JSON file
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(o => { o.IncludeScopes = true; o.UseUtcTimestamp = true; o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ "; });
builder.Logging.AddOrientFileLogging(builder.Configuration);

// ---------------------------------------------------------------- Kestrel limits (IIS in-process uses IISServerOptions + web.config)
builder.WebHost.ConfigureKestrel((ctx, k) =>
{
    k.AddServerHeader = false;
    k.Limits.MaxRequestBodySize = ctx.Configuration.GetValue<long?>("Api:MaxRequestBodyBytes") ?? 12L * 1024 * 1024;
    k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(30);
    k.Limits.MaxRequestHeadersTotalSize = 32 * 1024;
});
builder.Services.Configure<IISServerOptions>(o => o.MaxRequestBodySize = builder.Configuration.GetValue<long?>("Api:MaxRequestBodyBytes") ?? 12L * 1024 * 1024);

// ---------------------------------------------------------------- Core + API services
builder.Services.AddOrientCore(builder.Configuration);
builder.Services.AddOrientApiServices(builder.Configuration);
builder.Services.Configure<RateLimitSettings>(builder.Configuration.GetSection(RateLimitSettings.Section));

builder.Services.AddControllers(o => o.Filters.Add<AuditEventFilter>())
    .AddJsonOptions(o => ApiJson.Configure(o.JsonSerializerOptions))
    .ConfigureApiBehaviorOptions(o => o.InvalidModelStateResponseFactory = ctx =>
    {
        var errors = ctx.ModelState.Where(kv => kv.Value?.Errors.Count > 0)
            .ToDictionary(kv => string.IsNullOrEmpty(kv.Key) ? "body" : kv.Key, kv => kv.Value!.Errors.Select(e => string.IsNullOrEmpty(e.ErrorMessage) ? "Invalid value." : e.ErrorMessage).ToArray());
        var pd = Problems.Create(ctx.HttpContext, 400, ErrorCodes.ValidationFailed, "Bad request", "One or more fields are invalid.", errors);
        return new ObjectResult(pd) { StatusCode = 400, ContentTypes = { "application/problem+json" } };
    });
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();

// ---------------------------------------------------------------- AuthN / AuthZ
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer()
    // Office archive agent (Option B photo offload): API-key scheme, no device requirement. Disabled unless ArchiveAgent:ApiKeyHash is set.
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ArchiveAgentAuthenticationHandler>(ArchiveAgentDefaults.Scheme, _ => { });
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<ITokenService>((o, tokens) =>
    {
        o.MapInboundClaims = false;
        o.TokenValidationParameters = tokens.ValidationParameters;
        o.RequireHttpsMetadata = false; // symmetric key, no metadata endpoint
    });
builder.Services.AddAuthorization(o =>
{
    var device = new MobileDeviceRequirement();
    o.DefaultPolicy = new AuthorizationPolicyBuilder(JwtBearerDefaults.AuthenticationScheme).RequireAuthenticatedUser().AddRequirements(device).Build();
    o.AddPolicy(MobileDeviceRequirement.Policy, o.DefaultPolicy);
    // ArchiveAgent policy deliberately omits the mobile-device requirement (the agent is a server, not a phone).
    o.AddPolicy(ArchiveAgentDefaults.Policy, p => p
        .AddAuthenticationSchemes(ArchiveAgentDefaults.Scheme)
        .RequireAuthenticatedUser()
        .RequireRole(ArchiveAgentDefaults.Role));
});
// Policies "perm:{code}[|{code}]" are built on demand and evaluated against the CURRENT DB permissions (IPermissionResolver), not token claims.
builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermissionPolicyProvider>();
builder.Services.AddScoped<IAuthorizationHandler, MobileDeviceHandler>();
builder.Services.AddScoped<IAuthorizationHandler, PermissionHandler>();
builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, ProblemAuthorizationResultHandler>();

// ---------------------------------------------------------------- Rate limiting
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.OnRejected = async (ctx, ct) =>
    {
        if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry))
            ctx.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retry.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        await Problems.WriteAsync(ctx.HttpContext, 429, ErrorCodes.RateLimited, "Too many requests", "Too many requests. Please wait and try again.");
    };
    o.AddPolicy(RateLimitSettings.AuthPolicy, ctx =>
    {
        var s = ctx.RequestServices.GetRequiredService<IOptions<RateLimitSettings>>().Value;
        return RateLimitPartition.GetFixedWindowLimiter("ip:" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = s.AuthPermitPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    });
    // Security review L-03: token refresh/logout have their own, larger bucket so a login flood from one address (or a shared
    // proxy address) cannot sign the whole workforce out. Refresh tokens are 256-bit random, so this limit guards load only.
    o.AddPolicy(RateLimitSettings.SessionPolicy, ctx =>
    {
        var s = ctx.RequestServices.GetRequiredService<IOptions<RateLimitSettings>>().Value;
        return RateLimitPartition.GetFixedWindowLimiter("ip:" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = s.SessionPermitPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    });
    // Change-password is authenticated: limit per employee, not per address.
    o.AddPolicy(RateLimitSettings.PasswordPolicy, ctx =>
    {
        var s = ctx.RequestServices.GetRequiredService<IOptions<RateLimitSettings>>().Value;
        var key = ctx.User.FindFirstValue(OrientClaims.EmployeeId) is { } emp ? "emp:" + emp : "ip:" + ctx.Connection.RemoteIpAddress;
        return RateLimitPartition.GetFixedWindowLimiter(key,
            _ => new FixedWindowRateLimiterOptions { PermitLimit = s.AuthPermitPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    });
    o.AddPolicy(RateLimitSettings.IngestPolicy, ctx =>
    {
        var s = ctx.RequestServices.GetRequiredService<IOptions<RateLimitSettings>>().Value;
        var key = ctx.User.FindFirstValue(OrientClaims.EmployeeId) is { } emp ? "emp:" + emp : "ip:" + ctx.Connection.RemoteIpAddress;
        return RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = s.IngestBurst, TokensPerPeriod = s.IngestTokensPerMinute, ReplenishmentPeriod = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true
        });
    });
});

// ---------------------------------------------------------------- CORS (mobile needs none; only configured origins)
var corsOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
{
    if (corsOrigins.Length > 0) p.WithOrigins(corsOrigins).AllowAnyHeader().WithMethods("GET", "POST", "PUT");
}));

builder.Services.AddResponseCompression(o =>
{
    o.EnableForHttps = true; // responses carry no secrets mixed with attacker-controlled reflected input (BREACH not applicable to bearer APIs)
    o.Providers.Add<BrotliCompressionProvider>();
    o.Providers.Add<GzipCompressionProvider>();
    o.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(new[] { "application/problem+json", "text/csv" });
});

builder.Services.Configure<ForwardedHeadersOptions>(o => Orient.Hosting.ProxyTrust.Configure(o, builder.Configuration));
builder.Services.AddHsts(o => { o.MaxAge = TimeSpan.FromDays(365); o.IncludeSubDomains = false; });

builder.Services.AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("database", HealthStatus.Unhealthy, new[] { "ready" })
    .AddCheck<EvidenceStoreHealthCheck>("evidence-store", HealthStatus.Unhealthy, new[] { "ready" })
    .AddCheck<OllamaHealthCheck>("ollama", HealthStatus.Degraded);

builder.Services.AddOpenApi(o => o.AddDocumentTransformer((doc, _, _) =>
{
    doc.Info = new OpenApiInfo { Title = "OrientOne API", Version = "v1", Description = "Mobile + integration REST API (see docs/API.md)." };
    doc.Components ??= new OpenApiComponents();
    doc.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
    doc.Components.SecuritySchemes["Bearer"] = new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "JWT", Description = "Access token from POST api/v1/auth/login"
    };
    doc.Security ??= new List<OpenApiSecurityRequirement>();
    doc.Security.Add(new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("Bearer", doc)] = new List<string>() });
    return Task.CompletedTask;
}));

var app = builder.Build();

// Security review L-06: prove at startup that the antivirus scanner really works. While Api:AvScanFailClosed is true a broken
// scanner refuses every evidence upload (the phones keep the data and retry), so this must be visible in the log immediately.
_ = Task.Run(async () =>
{
    var av = app.Services.GetRequiredService<Orient.Infrastructure.Security.IAntivirusScanner>();
    if (!av.Enabled) return;
    var probe = await av.ScanAsync("orient-antivirus-startup-probe"u8.ToArray(), CancellationToken.None);
    if (probe != Orient.Infrastructure.Security.AvScanResult.Clean)
        app.Logger.LogCritical("Antivirus startup probe returned {Result}. Evidence uploads will be refused while Api:AvScanFailClosed is true. " +
                               "Check that Microsoft Defender is running (Get-MpComputerStatus) or set Api:AvScannerPath.", probe);
});

// ---------------------------------------------------------------- Pipeline
app.UseForwardedHeaders();
Orient.Hosting.ProxyTrust.UseUntrustedProxyWarning(app);
app.UseMiddleware<CorrelationIdMiddleware>();
app.UseExceptionHandler();
app.UseStatusCodePages(async ctx =>
{
    var r = ctx.HttpContext.Response;
    if (r.HasStarted || r.ContentLength > 0 || !string.IsNullOrEmpty(r.ContentType)) return;
    var code = r.StatusCode switch { 404 => ErrorCodes.NotFound, 405 => ErrorCodes.ValidationFailed, 415 => ErrorCodes.ValidationFailed, 401 => ErrorCodes.TokenInvalid, 403 => ErrorCodes.Forbidden, _ => ErrorCodes.ServerError };
    await Problems.WriteAsync(ctx.HttpContext, r.StatusCode, code, Problems.TitleFor(r.StatusCode));
});
if (!app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Testing"))
{
    app.UseHsts();
    app.UseHttpsRedirection();
}
app.UseResponseCompression();
app.UseRouting();
app.UseCors();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.UseMiddleware<CallerContextMiddleware>();
app.UseMiddleware<PasswordChangeGateMiddleware>();
app.UseMiddleware<SyncAuditMiddleware>();

if (app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("Api:EnableSwagger"))
{
    app.MapOpenApi();
    app.UseSwaggerUI(o => { o.SwaggerEndpoint("/openapi/v1.json", "Orient API v1"); o.RoutePrefix = "swagger"; });
}

app.MapHealthChecks("/" + ApiRoutes.Common.Health, new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    ResponseWriter = async (ctx, report) =>
    {
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            status = report.Status.ToString(),
            checks = report.Entries.ToDictionary(e => e.Key, e => new { status = e.Value.Status.ToString(), description = e.Value.Description }),
            durationMs = (int)report.TotalDuration.TotalMilliseconds
        }, ApiJson.Options));
    }
}).AllowAnonymous();

app.MapControllers();
app.Run();

/// <summary>Rate limiting settings (section "RateLimiting").</summary>
public sealed class RateLimitSettings
{
    public const string Section = "RateLimiting";
    public const string AuthPolicy = "auth";
    public const string IngestPolicy = "ingest";
    public const string SessionPolicy = "auth-session";
    public const string PasswordPolicy = "auth-password";
    public int AuthPermitPerMinute { get; set; } = 10;
    public int SessionPermitPerMinute { get; set; } = 120;
    public int IngestBurst { get; set; } = 120;
    public int IngestTokensPerMinute { get; set; } = 120;
}

public partial class Program;
