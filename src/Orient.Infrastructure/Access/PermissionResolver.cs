using System.Data;
using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Orient.Application.Abstractions;
using Orient.Application.Common;
using Orient.Application.Security;
using Orient.Domain;

namespace Orient.Infrastructure.Access;

/// <summary>Section "Access".</summary>
public sealed class AccessOptions
{
    public const string Section = "Access";
    /// <summary>Server-side cache of resolved permissions per employee (design §1.4: at most 30 s). 0 disables the cache.</summary>
    public int PermissionCacheSeconds { get; set; } = 30;
}

/// <summary>Effective access of one employee from dbo.usp_AppAccess_GetEffective (current DB state, not token claims).</summary>
public sealed record EffectiveAccess(
    int EmployeeId,
    bool IsActive,
    IReadOnlySet<string> Permissions,
    string DataScope,
    string? ScopeSource,
    int AccessVersion)
{
    public bool Has(string permission) => Permissions.Contains(permission);
    public bool HasAny(params string[] permissions) => permissions.Any(Permissions.Contains);
    public string PermissionsHash => EffectivePermissions.Hash(Permissions);

    public static EffectiveAccess None(int employeeId) =>
        new(employeeId, false, new HashSet<string>(StringComparer.Ordinal), DataScopeRules.Self, null, 0);
}

/// <summary>
/// Resolves the CURRENT effective permissions + data scope of an employee (design §1.4). Used by the API authorization
/// handler, by every service-level permission check and (in-process) by the portal. Results are cached for at most
/// <see cref="AccessOptions.PermissionCacheSeconds"/> (≤ 30 s) and evicted in-process by every change made through
/// <see cref="AccessControlService"/>. A change made in another process (portal, SQL) becomes effective within the cache window.
/// </summary>
public interface IPermissionResolver
{
    Task<EffectiveAccess> GetAsync(int employeeId, CancellationToken ct = default);
    /// <summary>Drops the cached entry of one employee (after a user-level change).</summary>
    void Evict(int employeeId);
    /// <summary>Drops every cached entry (after a role-level change).</summary>
    void EvictAll();
}

public sealed class SqlPermissionResolver(IDbConnectionFactory factory, IMemoryCache cache, IOptions<AccessOptions> options) : IPermissionResolver
{
    private CancellationTokenSource _generation = new();
    private static string Key(int id) => "orient:access:" + id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private sealed class HeaderRow
    {
        public int EmployeeID { get; set; }
        public bool IsActive { get; set; }
        public string? DataScope { get; set; }
        public string? ScopeSource { get; set; }
        public int? AccessVersion { get; set; }
    }

    public async Task<EffectiveAccess> GetAsync(int employeeId, CancellationToken ct = default)
    {
        if (employeeId <= 0) return EffectiveAccess.None(employeeId);
        if (cache.TryGetValue(Key(employeeId), out EffectiveAccess? hit) && hit is not null) return hit;

        using var cn = await factory.OpenAsync(ct);
        var access = await LoadAsync(cn, employeeId, ct);

        var seconds = Math.Clamp(options.Value.PermissionCacheSeconds, 0, 30);
        if (seconds > 0)
        {
            using var entry = cache.CreateEntry(Key(employeeId));
            entry.Value = access;
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(seconds);
            entry.AddExpirationToken(new CancellationChangeToken(Volatile.Read(ref _generation).Token));
        }
        return access;
    }

    /// <summary>Uncached read on an existing connection (also usable inside a transaction).</summary>
    public static async Task<EffectiveAccess> LoadAsync(IDbConnection cn, int employeeId, CancellationToken ct, IDbTransaction? tx = null)
    {
        using var grid = await cn.QueryMultipleAsync(new CommandDefinition("dbo.usp_AppAccess_GetEffective", new { EmployeeID = employeeId }, tx,
            commandType: CommandType.StoredProcedure, cancellationToken: ct));
        var perms = (await grid.ReadAsync<(int PermissionID, string PermissionCode)>()).Select(p => p.PermissionCode.Trim()).ToHashSet(StringComparer.Ordinal);
        var h = await grid.ReadSingleAsync<HeaderRow>();
        if (!h.IsActive) return EffectiveAccess.None(employeeId) with { AccessVersion = h.AccessVersion ?? 0 };
        return new EffectiveAccess(employeeId, true, perms, DataScopeRules.Normalize(h.DataScope) ?? DataScopeRules.Self, h.ScopeSource, h.AccessVersion ?? 0);
    }

    public void Evict(int employeeId) => cache.Remove(Key(employeeId));

    public void EvictAll()
    {
        var old = Interlocked.Exchange(ref _generation, new CancellationTokenSource());
        try { old.Cancel(); } catch (ObjectDisposedException) { /* already gone */ }
    }
}

/// <summary>
/// The actor abstraction shared by API, portal and workers.
/// <para>
/// Every Infrastructure service of the enterprise modules takes a <see cref="CallerContext"/> ("the actor"). The API builds it
/// from the JWT (device + session) and the CURRENT DB permissions; the portal builds it with <see cref="ForPortalAsync"/> from
/// its cookie user (DeviceId = Guid.Empty, SessionId = Guid.Empty). Permissions and DataScope in the actor always come from
/// <see cref="IPermissionResolver"/> — never from token/cookie claims. Services must not assume a device: use
/// <see cref="ActorExtensions.IsMobileSession"/> where a device binding is required (e.g. salary-slip grants).
/// </para>
/// </summary>
public sealed class ActorFactory(IPermissionResolver resolver)
{
    public async Task<CallerContext> ForPortalAsync(int employeeId, string employeeCode, int? departmentId, string? ipAddress, string? userAgent,
        string? correlationId, CancellationToken ct = default)
    {
        var access = await resolver.GetAsync(employeeId, ct);
        return new CallerContext
        {
            EmployeeId = employeeId, EmployeeCode = employeeCode, DeviceId = Guid.Empty, SessionId = Guid.Empty, DepartmentId = departmentId,
            DataScope = access.DataScope, Permissions = access.Permissions, IpAddress = ipAddress, UserAgent = Truncate(userAgent, 400),
            CorrelationId = correlationId
        };
    }

    /// <summary>Re-binds an actor (e.g. built from claims) to the CURRENT DB permissions and scope.</summary>
    public async Task<CallerContext> RefreshAsync(CallerContext caller, CancellationToken ct = default)
    {
        var access = await resolver.GetAsync(caller.EmployeeId, ct);
        return caller with { Permissions = access.Permissions, DataScope = access.DataScope };
    }

    private static string? Truncate(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}

public static class ActorExtensions
{
    /// <summary>True when the actor is a mobile session (bound to a device); false for portal/system actors.</summary>
    public static bool IsMobileSession(this CallerContext c) => c.DeviceId != Guid.Empty;

    public static bool HasAny(this CallerContext c, params string[] permissions) => permissions.Any(c.Permissions.Contains);
}

/// <summary>SQL fragments for the single scope source dbo.fn_AppAccessibleEmployees (design §1.3).</summary>
public static class ScopeSql
{
    /// <summary>Predicate "<paramref name="employeeIdColumn"/> is visible to @<paramref name="viewerParam"/>".</summary>
    public static string Accessible(string employeeIdColumn, string viewerParam = "scopeViewer") =>
        $"{employeeIdColumn} IN (SELECT sae.EmployeeID FROM dbo.fn_AppAccessibleEmployees(@{viewerParam}) AS sae)";

    public static async Task<bool> CanSeeAsync(IDbConnection cn, IDbTransaction? tx, int viewerId, int subjectId, CancellationToken ct) =>
        viewerId == subjectId || await cn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM dbo.fn_AppAccessibleEmployees(@viewerId) WHERE EmployeeID = @subjectId", new { viewerId, subjectId }, tx, cancellationToken: ct)) > 0;
}
