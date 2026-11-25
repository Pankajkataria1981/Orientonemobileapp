using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Orient.Application.Common;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Access;
using Orient.Infrastructure.Audit;
using Orient.Infrastructure.Security;

namespace Orient.API.Hosting;

/// <summary>Succeeds when the caller CURRENTLY holds any of <see cref="AnyOf"/> (resolved from the DB, not from token claims).</summary>
public sealed class PermissionRequirement(IReadOnlyList<string> anyOf) : IAuthorizationRequirement
{
    public IReadOnlyList<string> AnyOf { get; } = anyOf;
}

public sealed class PermissionAuthorizationFailure(string code, string message, IReadOnlyList<string> required) : AuthorizationFailureReason(null!, message)
{
    public string Code { get; } = code;
    public IReadOnlyList<string> Required { get; } = required;
}

/// <summary>
/// [RequirePermission(a, b, …)] = policy "perm:a|b|…": authenticated + approved device + ANY of the codes in the caller's current
/// effective permissions (IPermissionResolver, cache ≤ 30 s, evicted on change). Denied ⇒ 403 FORBIDDEN + AppAuditEvent Denied.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true)]
public sealed class RequirePermissionAttribute(params string[] anyOf) : AuthorizeAttribute(Permissions.PolicyPrefix + string.Join('|', anyOf));

/// <summary>Builds "perm:{code}[|{code}…]" policies on demand (every Permissions.* code and any-of combinations).</summary>
public sealed class PermissionPolicyProvider(IOptions<AuthorizationOptions> options) : IAuthorizationPolicyProvider
{
    private readonly DefaultAuthorizationPolicyProvider _fallback = new(options);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, AuthorizationPolicy> _cache = new(StringComparer.Ordinal);

    public Task<AuthorizationPolicy> GetDefaultPolicyAsync() => _fallback.GetDefaultPolicyAsync();
    public Task<AuthorizationPolicy?> GetFallbackPolicyAsync() => _fallback.GetFallbackPolicyAsync();

    public Task<AuthorizationPolicy?> GetPolicyAsync(string policyName)
    {
        if (!policyName.StartsWith(Permissions.PolicyPrefix, StringComparison.Ordinal)) return _fallback.GetPolicyAsync(policyName);
        var codes = policyName[Permissions.PolicyPrefix.Length..].Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (codes.Length == 0 || codes.Any(c => !PermissionRegistry.IsKnown(c))) return _fallback.GetPolicyAsync(policyName);
        return Task.FromResult<AuthorizationPolicy?>(_cache.GetOrAdd(policyName, _ =>
            new AuthorizationPolicyBuilder(JwtBearerDefaults.AuthenticationScheme).RequireAuthenticatedUser()
                .AddRequirements(new MobileDeviceRequirement(), new PermissionRequirement(codes)).Build()));
    }
}

public sealed class PermissionHandler(IPermissionResolver resolver) : AuthorizationHandler<PermissionRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, PermissionRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated != true) return;
        if (context.User.HasClaim(c => c.Type == OrientExtraClaims.PasswordChangeRequired))
        {
            context.Fail(new PermissionAuthorizationFailure(ErrorCodes.MustChangePassword, "You must change your password before using the app.", requirement.AnyOf));
            return;
        }
        if (!int.TryParse(context.User.FindFirstValue(OrientClaims.EmployeeId), NumberStyles.Integer, CultureInfo.InvariantCulture, out var employeeId))
        {
            context.Fail(new PermissionAuthorizationFailure(ErrorCodes.TokenInvalid, "The access token has no employee.", requirement.AnyOf));
            return;
        }
        var access = await resolver.GetAsync(employeeId, CancellationToken.None);
        if (access.IsActive && requirement.AnyOf.Any(access.Has)) context.Succeed(requirement);
        else context.Fail(new PermissionAuthorizationFailure(ErrorCodes.Forbidden, "You do not have permission for this operation.", requirement.AnyOf));
    }
}

/// <summary>
/// Resolves the CallerContext once per authenticated request with the CURRENT effective permissions and data scope (design §1.4).
/// Restricted (must-change-password) tokens get no permissions. Runs after authorization.
/// </summary>
public sealed class CallerContextMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext ctx, IPermissionResolver resolver)
    {
        if (ctx.User.Identity?.IsAuthenticated == true && ctx.User.FindFirstValue(OrientClaims.EmployeeId) is not null)
        {
            var fromClaims = ctx.Caller();
            if (ctx.User.HasClaim(c => c.Type == OrientExtraClaims.PasswordChangeRequired))
                ctx.Items[typeof(CallerContext)] = fromClaims with { Permissions = new HashSet<string>(StringComparer.Ordinal), DataScope = "self" };
            else
            {
                var access = await resolver.GetAsync(fromClaims.EmployeeId, ctx.RequestAborted);
                ctx.Items[typeof(CallerContext)] = fromClaims with { Permissions = access.IsActive ? access.Permissions : new HashSet<string>(StringComparer.Ordinal), DataScope = access.DataScope };
            }
        }
        await next(ctx);
    }
}

/// <summary>Writes the Denied audit event for an authorization (permission) failure.</summary>
public static class DeniedAudit
{
    public static async Task WriteAsync(HttpContext ctx, IReadOnlyList<string> required)
    {
        var writer = ctx.RequestServices.GetService<IAuditEventWriter>();
        if (writer is null) return;
        var meta = ctx.GetEndpoint()?.Metadata.GetMetadata<AuditEventAttribute>();
        CallerContext? caller = null;
        try { caller = ctx.Caller(); } catch (OrientApiException) { /* no usable token */ }
        var entry = AuditEventEntry.For(caller, meta?.Module ?? AuditModules.Access, meta?.Action ?? "PermissionDenied", meta?.EntityType,
            meta?.EntityRouteKey is { } key && ctx.Request.RouteValues.TryGetValue(key, out var v) ? Convert.ToString(v, CultureInfo.InvariantCulture) : null,
            AuditEventCategory.Access, AuditEventResult.Denied, AuditEventSeverity.Warning) with
        {
            IpAddress = ctx.Connection.RemoteIpAddress?.ToString(), CorrelationId = ctx.TraceIdentifier,
            Metadata = new { method = ctx.Request.Method, path = ctx.Request.Path.Value, requiredAnyOf = required }
        };
        await writer.TryWriteAsync(entry, CancellationToken.None);
    }
}
