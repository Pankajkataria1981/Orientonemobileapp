using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Orient.Application.Common;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Security;
using Orient.Infrastructure.Services;

namespace Orient.API.Hosting;

/// <summary>Device trust requirement: the token's dev_id must be an APPROVED device of the same, active employee (cached 60 s).</summary>
public sealed class MobileDeviceRequirement : IAuthorizationRequirement
{
    public const string Policy = "MobileDevice";
}

public sealed class DeviceAuthorizationFailure(string code, string message) : AuthorizationFailureReason(null!, message)
{
    public string Code { get; } = code;
}

public sealed class MobileDeviceHandler(DeviceService devices) : AuthorizationHandler<MobileDeviceRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, MobileDeviceRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated != true) return;
        if (!Guid.TryParse(context.User.FindFirstValue(OrientClaims.DeviceId), out var deviceId) ||
            !int.TryParse(context.User.FindFirstValue(OrientClaims.EmployeeId), NumberStyles.Integer, CultureInfo.InvariantCulture, out var employeeId))
        {
            context.Fail(new DeviceAuthorizationFailure(ErrorCodes.TokenInvalid, "The access token is not bound to a device."));
            return;
        }
        var check = await devices.GetStatusAsync(deviceId, CancellationToken.None);
        if (!check.Exists || check.EmployeeId != employeeId || check.Status is DeviceStatus.Revoked or DeviceStatus.Blocked)
            context.Fail(new DeviceAuthorizationFailure(ErrorCodes.DeviceRevoked, "This phone has been revoked or blocked. Sign in again or contact your administrator."));
        else if (check.Status == DeviceStatus.PendingApproval)
            context.Fail(new DeviceAuthorizationFailure(ErrorCodes.DevicePending, "This phone is waiting for administrator approval."));
        else if (!check.EmployeeActive)
            context.Fail(new DeviceAuthorizationFailure(ErrorCodes.AccountInactive, "This account is inactive."));
        else
            context.Succeed(requirement);
    }
}

/// <summary>Writes ProblemDetails for 401/403 (DEVICE_REVOKED ⇒ 401 so the app wipes its tokens).</summary>
public sealed class ProblemAuthorizationResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext ctx, AuthorizationPolicy policy, PolicyAuthorizationResult result)
    {
        if (result.Succeeded) { await _default.HandleAsync(next, ctx, policy, result); return; }
        if (result.Challenged)
        {
            ctx.Response.Headers.WWWAuthenticate = "Bearer";
            await Problems.WriteAsync(ctx, 401, ErrorCodes.TokenInvalid, "Unauthorized", "A valid access token is required.");
            return;
        }
        var device = result.AuthorizationFailure?.FailureReasons.OfType<DeviceAuthorizationFailure>().FirstOrDefault();
        if (device is not null)
        {
            var status = device.Code is ErrorCodes.DeviceRevoked or ErrorCodes.AccountInactive or ErrorCodes.TokenInvalid ? 401 : 403;
            await Problems.WriteAsync(ctx, status, device.Code, Problems.TitleFor(status), device.Message);
            return;
        }
        var permission = result.AuthorizationFailure?.FailureReasons.OfType<PermissionAuthorizationFailure>().FirstOrDefault();
        if (permission?.Code == ErrorCodes.MustChangePassword)
        {
            await Problems.WriteAsync(ctx, 403, ErrorCodes.MustChangePassword, "Forbidden", permission.Message);
            return;
        }
        // design §8: denied ⇒ 403 FORBIDDEN + AppAuditEvent Denied
        await DeniedAudit.WriteAsync(ctx, permission?.Required ?? Array.Empty<string>());
        await Problems.WriteAsync(ctx, 403, ErrorCodes.Forbidden, "Forbidden", "You do not have permission for this operation.");
    }
}

/// <summary>Marks endpoints usable with a restricted (must-change-password) token: change-password, me, logout, register-device.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class AllowDuringPasswordChangeAttribute : Attribute;

/// <summary>Rejects restricted tokens (claim pwd_chg) on every other endpoint with 403 MUST_CHANGE_PASSWORD.</summary>
public sealed class PasswordChangeGateMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext ctx)
    {
        if (ctx.User.HasClaim(c => c.Type == OrientExtraClaims.PasswordChangeRequired) &&
            ctx.GetEndpoint() is { } ep && ep.Metadata.GetMetadata<AllowDuringPasswordChangeAttribute>() is null &&
            ep.Metadata.GetMetadata<IAllowAnonymous>() is null)
        {
            await Problems.WriteAsync(ctx, 403, ErrorCodes.MustChangePassword, "Forbidden", "You must change your password before using the app.");
            return;
        }
        await next(ctx);
    }
}

public static class CallerContextExtensions
{
    /// <summary>Builds the CallerContext from the validated JWT and request headers.</summary>
    public static CallerContext Caller(this HttpContext ctx)
    {
        if (ctx.Items.TryGetValue(typeof(CallerContext), out var cached) && cached is CallerContext c) return c;
        var u = ctx.User;
        if (u.Identity?.IsAuthenticated != true || !int.TryParse(u.FindFirstValue(OrientClaims.EmployeeId), NumberStyles.Integer, CultureInfo.InvariantCulture, out var emp))
            throw new OrientApiException(401, ErrorCodes.TokenInvalid, "A valid access token is required.");
        DateTime? deviceClock = null;
        if (ctx.Request.Headers.TryGetValue(ApiRoutes.DeviceClockHeader, out var clockHeader) &&
            DateTimeOffset.TryParse(clockHeader.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
            deviceClock = dto.UtcDateTime;
        c = new CallerContext
        {
            EmployeeId = emp,
            EmployeeCode = u.FindFirstValue(OrientClaims.EmployeeCode) ?? "",
            DeviceId = Guid.TryParse(u.FindFirstValue(OrientClaims.DeviceId), out var dev) ? dev : Guid.Empty,
            SessionId = Guid.TryParse(u.FindFirstValue(OrientClaims.SessionId), out var sid) ? sid : Guid.Empty,
            DepartmentId = int.TryParse(u.FindFirstValue(OrientClaims.DepartmentId), NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? d : null,
            DataScope = u.FindFirstValue(OrientClaims.DataScope) ?? "self",
            // Deny by default: CallerContextMiddleware replaces this with the CURRENT DB permissions (token claims are only a hint).
            Permissions = new HashSet<string>(StringComparer.Ordinal),
            IpAddress = ctx.Connection.RemoteIpAddress?.ToString(),
            UserAgent = ctx.Request.Headers.UserAgent.ToString(),
            AppVersion = ctx.Request.Headers[ApiRoutes.AppVersionHeader].ToString() is { Length: > 0 } v ? v : null,
            CorrelationId = ctx.TraceIdentifier,
            DeviceClockUtc = deviceClock
        };
        ctx.Items[typeof(CallerContext)] = c;
        return c;
    }

    public static RequestInfo RequestInfo(this HttpContext ctx) => new(
        ctx.Connection.RemoteIpAddress?.ToString(), ctx.Request.Headers.UserAgent.ToString(),
        ctx.Request.Headers[ApiRoutes.AppVersionHeader].ToString() is { Length: > 0 } v ? v : null, ctx.TraceIdentifier);
}
