using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Orient.Application.Common;
using Orient.Domain;
using Orient.Infrastructure.Access;
using Orient.Infrastructure.Audit;

namespace Orient.Admin.Security;

/// <summary>
/// Design §1.4: portal permission checks use the CURRENT database permissions (<see cref="IPermissionResolver"/>, cached ≤ 30 s and
/// evicted in-process by every access change made through this portal), not the cookie claims. The cookie keeps the claims only as
/// a hint (they are refreshed every 5 minutes by the cookie re-validation).
/// </summary>
public static class PortalAccessItems
{
    public const string Key = "orient.portal.access";

    public static EffectiveAccess? Get(HttpContext? ctx) =>
        ctx is not null && ctx.Items.TryGetValue(Key, out var v) ? v as EffectiveAccess : null;
}

/// <summary>Loads the signed-in user's effective access once per request (after authentication, before authorization).</summary>
public sealed class PortalAccessMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext ctx, IPermissionResolver resolver)
    {
        if (ctx.User.Identity?.IsAuthenticated == true)
        {
            var id = ClaimReader.EmployeeId(ctx.User);
            if (id > 0) ctx.Items[PortalAccessItems.Key] = await resolver.GetAsync(id, ctx.RequestAborted);
        }
        await next(ctx);
    }
}

/// <summary>Requirement "holds at least one of these permission codes" (current DB state).</summary>
public sealed class PermissionRequirement(params string[] anyOf) : IAuthorizationRequirement
{
    public IReadOnlyList<string> AnyOf { get; } = anyOf;
}

public sealed class PermissionAuthorizationHandler(IPermissionResolver resolver, IHttpContextAccessor accessor) : AuthorizationHandler<PermissionRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, PermissionRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated != true) return;
        var id = ClaimReader.EmployeeId(context.User);
        if (id <= 0) return;
        var access = PortalAccessItems.Get(accessor.HttpContext) is { EmployeeId: var cached } a && cached == id ? a : await resolver.GetAsync(id);
        if (access.IsActive && requirement.AnyOf.Any(access.Has)) context.Succeed(requirement);
    }
}

/// <summary>Policies that need any one of several permissions (menu groups with mixed rights).</summary>
public static class PortalPolicies
{
    public const string LeaveAny = "any:leave";
    public const string BroadcastAny = "any:broadcast";
    public const string SalarySlipAny = "any:salaryslip";

    public static readonly string[] Leave = { Permissions.LeaveAdmin, Permissions.LeaveApproveTeam, Permissions.LeaveViewTeam };
    public static readonly string[] Broadcast =
        { Permissions.BroadcastCreateTeam, Permissions.BroadcastCreateDept, Permissions.BroadcastCreateAll, Permissions.BroadcastReports, Permissions.BroadcastAdmin };
    public static readonly string[] SalarySlip = { Permissions.SalarySlipImport, Permissions.SalarySlipAdmin, Permissions.SalarySlipUpload };

    public static void Register(AuthorizationOptions o)
    {
        foreach (var p in Permissions.All)
            o.AddPolicy(Permissions.Policy(p), b => b.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(p)));
        o.AddPolicy(LeaveAny, b => b.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Leave)));
        o.AddPolicy(BroadcastAny, b => b.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(Broadcast)));
        o.AddPolicy(SalarySlipAny, b => b.RequireAuthenticatedUser().AddRequirements(new PermissionRequirement(SalarySlip)));
    }
}

/// <summary>
/// The enterprise-module actor for the signed-in portal user (<see cref="ActorFactory.ForPortalAsync"/>: DeviceId = Guid.Empty,
/// permissions and data scope from the resolver). Built once per request.
/// </summary>
public sealed class PortalActor(ActorFactory factory, ICurrentUser me, IHttpContextAccessor accessor)
{
    private CallerContext? _caller;

    public async Task<CallerContext> GetAsync(CancellationToken ct = default) =>
        _caller ??= await factory.ForPortalAsync(me.EmployeeId, me.EmployeeCode, me.DepartmentId, me.IpAddress, me.UserAgent,
            "portal:" + (accessor.HttpContext?.TraceIdentifier ?? Guid.NewGuid().ToString("N")), ct);
}

/// <summary>Records portal authorisation denials (403) in the central audit trail (AppAuditEvent, result Denied).</summary>
public static class PortalDenialAudit
{
    public static async Task WriteAsync(HttpContext ctx)
    {
        try
        {
            var writer = ctx.RequestServices.GetService<IAuditEventWriter>();
            if (writer is null) return;
            var id = ClaimReader.EmployeeId(ctx.User);
            var ua = ctx.Request.Headers.UserAgent.ToString();
            await writer.TryWriteAsync(new AuditEventEntry
            {
                Module = "Portal", Action = "AccessDenied", EntityType = "Page", EntityId = Truncate(ctx.Request.Path.Value, 100),
                Category = AuditEventCategory.Security, Result = AuditEventResult.Denied, Severity = AuditEventSeverity.Warning,
                EmployeeId = id > 0 ? id : null, EmployeeCode = ctx.User.FindFirst(OrientClaims.EmployeeCode)?.Value,
                IpAddress = ctx.Connection.RemoteIpAddress?.ToString(), CorrelationId = "portal:" + ctx.TraceIdentifier,
                Metadata = new { method = ctx.Request.Method, userAgent = Truncate(ua, 300) }
            });
        }
        catch (Exception) { /* never break the 403 response */ }
    }

    private static string? Truncate(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}

public static class AccessDisplay
{
    public static string Days(decimal? d) => d?.ToString("0.##", CultureInfo.InvariantCulture) ?? "—";
}
