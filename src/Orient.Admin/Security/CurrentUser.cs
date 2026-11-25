using System.Security.Claims;
using Orient.Domain;

namespace Orient.Admin.Security;

/// <summary>Claim names used only by the portal cookie (in addition to <see cref="OrientClaims"/>).</summary>
public static class PortalClaims
{
    public const string SecurityStamp = "sstamp";
    public const string MustChangePassword = "must_change_pwd";
    public const string FullName = "full_name";
}

/// <summary>Strongly typed view of the signed-in portal user (request scoped).</summary>
public interface ICurrentUser
{
    bool IsAuthenticated { get; }
    int EmployeeId { get; }
    string EmployeeCode { get; }
    string FullName { get; }
    int? DepartmentId { get; }
    string DataScope { get; }
    bool IsSuperAdmin { get; }
    string? IpAddress { get; }
    string? UserAgent { get; }
    bool Has(string permission);
    bool HasAny(params string[] permissions) => permissions.Any(Has);
    IReadOnlySet<string> Permissions { get; }
}

/// <summary>
/// Permissions and data scope come from the CURRENT database state (<see cref="PortalAccessItems"/>, loaded per request through
/// IPermissionResolver by <see cref="PortalAccessMiddleware"/>); the cookie claims are only a fallback outside an HTTP request.
/// </summary>
public sealed class CurrentUser(IHttpContextAccessor accessor) : ICurrentUser
{
    private ClaimsPrincipal? Principal => accessor.HttpContext?.User;
    private Orient.Infrastructure.Access.EffectiveAccess? Access =>
        PortalAccessItems.Get(accessor.HttpContext) is { } a && a.EmployeeId == ClaimReader.EmployeeId(Principal) ? a : null;

    public bool IsAuthenticated => Principal?.Identity?.IsAuthenticated == true;
    public int EmployeeId => ClaimReader.EmployeeId(Principal);
    public string EmployeeCode => Principal?.FindFirstValue(OrientClaims.EmployeeCode) ?? "";
    public string FullName => Principal?.FindFirstValue(PortalClaims.FullName) ?? "";
    public int? DepartmentId => ClaimReader.DepartmentId(Principal);
    public string DataScope => Access is { } a ? (a.IsActive ? a.DataScope : "self") : ClaimReader.Scope(Principal);
    public bool IsSuperAdmin => Principal?.IsInRole(Roles.SuperAdmin) == true;
    public string? IpAddress => accessor.HttpContext?.Connection.RemoteIpAddress?.ToString();
    public string? UserAgent
    {
        get
        {
            var ua = accessor.HttpContext?.Request.Headers.UserAgent.ToString();
            return string.IsNullOrEmpty(ua) ? null : ua.Length > 400 ? ua[..400] : ua;
        }
    }

    public IReadOnlySet<string> Permissions =>
        Access?.Permissions
        ?? Principal?.FindAll(OrientClaims.Permission).Select(c => c.Value).ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>();

    public bool Has(string permission) => Access is { } a ? a.IsActive && a.Has(permission) : Principal?.HasClaim(OrientClaims.Permission, permission) == true;
}

public static class ClaimReader
{
    public static int EmployeeId(ClaimsPrincipal? p) =>
        int.TryParse(p?.FindFirstValue(OrientClaims.EmployeeId), out var id) ? id : 0;

    public static int? DepartmentId(ClaimsPrincipal? p) =>
        int.TryParse(p?.FindFirstValue(OrientClaims.DepartmentId), out var id) ? id : null;

    public static string Scope(ClaimsPrincipal? p) => p?.FindFirstValue(OrientClaims.DataScope) ?? "self";
}
