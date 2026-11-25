using System.Data;
using Dapper;
using Orient.Application.Abstractions;
using Orient.Application.Common;
using Orient.Application.Security;
using Orient.Contracts.Auth;
using Orient.Domain;
using Orient.Infrastructure.Data;

namespace Orient.Infrastructure.Services;

public sealed record EmployeeAccess(IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions, string DataScope);

/// <summary>Employee profile, roles/permissions and data-scope checks (shared by auth and read endpoints).</summary>
public sealed class EmployeeDirectory(IDbConnectionFactory factory)
{
    public async Task<EmployeeScopeInfo?> GetScopeInfoAsync(int employeeId, CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        return await GetScopeInfoAsync(cn, employeeId, ct);
    }

    public static async Task<EmployeeScopeInfo?> GetScopeInfoAsync(IDbConnection cn, int employeeId, CancellationToken ct)
    {
        var r = await cn.QuerySingleOrDefaultAsync<ScopeRow>(new CommandDefinition(
            "SELECT EmployeeID, DepartmentID, ManagerEmployeeID, IsActive FROM dbo.AppEmployee WHERE EmployeeID = @employeeId", new { employeeId }, cancellationToken: ct));
        return r is null ? null : new EmployeeScopeInfo(r.EmployeeID, r.DepartmentID, r.ManagerEmployeeID, r.IsActive);
    }

    /// <summary>
    /// Throws 404 when the subject does not exist and 403 when the caller lacks permission or scope. Own records are always
    /// accessible. Scope = dbo.fn_AppAccessibleEmployees (single source of truth, design §1.3: "team" = the whole reporting
    /// hierarchy). Tracking permissions are exempt from the scope when the caller holds tracking.view.all.
    /// The caller's permissions must be the CURRENT ones (CallerContext built from IPermissionResolver).
    /// </summary>
    public async Task<EmployeeScopeInfo> EnsureCanAccessAsync(CallerContext caller, int subjectEmployeeId, string permission, CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        var subject = await GetScopeInfoAsync(cn, subjectEmployeeId, ct) ?? throw OrientApiException.NotFound("Employee not found.");
        if (subject.EmployeeId == caller.EmployeeId) return subject;
        if (!caller.Has(permission)) throw OrientApiException.Forbidden("You are not allowed to view this employee's records.");
        if (IsTrackingPermission(permission) && caller.Has(Permissions.TrackingViewAll)) return subject;
        if (!await Access.ScopeSql.CanSeeAsync(cn, null, caller.EmployeeId, subject.EmployeeId, ct))
            throw OrientApiException.Forbidden("You are not allowed to view this employee's records.");
        return subject;
    }

    private static bool IsTrackingPermission(string p) => p is Permissions.TrackingViewHistory or Permissions.TrackingViewLive;

    /// <summary>SQL predicate restricting an employee alias to the caller's scope (dbo.fn_AppAccessibleEmployees(@me)).</summary>
    public static string ScopePredicate(string alias) =>
        $"({alias}.EmployeeID = @me OR {alias}.EmployeeID IN (SELECT sae.EmployeeID FROM dbo.fn_AppAccessibleEmployees(@me) AS sae))";

    public static object ScopeParams(CallerContext c) => new { scope = c.DataScope, me = c.EmployeeId, dept = c.DepartmentId };

    /// <summary>Roles + CURRENT effective permissions (roles ∪ G overrides − D overrides) + effective scope (token hint, auth/me).</summary>
    public static async Task<EmployeeAccess> GetAccessAsync(IDbConnection cn, int employeeId, CancellationToken ct)
    {
        var roles = (await cn.QueryAsync<string>(new CommandDefinition("""
            SELECT r.RoleName FROM dbo.AppUserRole AS ur JOIN dbo.AppRole AS r ON r.RoleID = ur.RoleID
            WHERE ur.EmployeeID = @employeeId AND r.IsActive = 1
            """, new { employeeId }, cancellationToken: ct))).ToList();
        var access = await Access.SqlPermissionResolver.LoadAsync(cn, employeeId, ct);
        return new EmployeeAccess(roles, access.Permissions.OrderBy(p => p, StringComparer.Ordinal).ToList(), access.DataScope);
    }

    private sealed class ScopeRow
    {
        public int EmployeeID { get; set; }
        public int? DepartmentID { get; set; }
        public int? ManagerEmployeeID { get; set; }
        public bool IsActive { get; set; }
    }

    private sealed class ProfileRow
    {
        public int EmployeeID { get; set; }
        public string EmployeeCode { get; set; } = "";
        public string FullName { get; set; } = "";
        public string? FullNameHindi { get; set; }
        public string? DepartmentName { get; set; }
        public string? Designation { get; set; }
        public string? Mobile { get; set; }
        public string PreferredLanguage { get; set; } = "en";
        public string? ReferencePhotoPath { get; set; }
    }

    public static async Task<EmployeeProfileDto?> GetProfileAsync(IDbConnection cn, int employeeId, EmployeeAccess access, CancellationToken ct)
    {
        var e = await cn.QuerySingleOrDefaultAsync<ProfileRow>(new CommandDefinition("""
            SELECT e.EmployeeID, e.EmployeeCode, e.FullName, e.FullNameHindi, d.DepartmentName, e.Designation, e.Mobile, e.PreferredLanguage, e.ReferencePhotoPath
            FROM dbo.AppEmployee AS e LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
            WHERE e.EmployeeID = @employeeId
            """, new { employeeId }, cancellationToken: ct));
        if (e is null) return null;
        var locations = (await cn.QueryAsync<(int ReportingLocationID, string LocationName, decimal Latitude, decimal Longitude, int RadiusMeters, bool IsPrimary)>(new CommandDefinition("""
            SELECT l.ReportingLocationID, l.LocationName, l.Latitude, l.Longitude, l.RadiusMeters, el.IsPrimary
            FROM dbo.AppEmployeeLocation AS el JOIN dbo.AppReportingLocation AS l ON l.ReportingLocationID = el.ReportingLocationID
            WHERE el.EmployeeID = @employeeId AND l.IsActive = 1 ORDER BY el.IsPrimary DESC, l.LocationName
            """, new { employeeId }, cancellationToken: ct))).ToList();
        var categories = (await cn.QueryAsync<byte>(new CommandDefinition(
            "SELECT Category FROM dbo.AppEmployeeAttendanceCategory WHERE EmployeeID = @employeeId ORDER BY Category", new { employeeId }, cancellationToken: ct))).ToList();

        return new EmployeeProfileDto
        {
            EmployeeId = e.EmployeeID, EmployeeCode = e.EmployeeCode, FullName = e.FullName, FullNameHindi = e.FullNameHindi,
            Department = e.DepartmentName, Designation = e.Designation, Mobile = e.Mobile, PreferredLanguage = e.PreferredLanguage,
            Roles = access.Roles, Permissions = access.Permissions,
            ReportingLocations = locations.Select(l => new ReportingLocationDto
            {
                LocationId = l.ReportingLocationID, Name = l.LocationName, Latitude = (double)l.Latitude, Longitude = (double)l.Longitude,
                RadiusMeters = l.RadiusMeters, IsPrimary = l.IsPrimary
            }).ToList(),
            // No explicit configuration = every category is allowed (documented in docs/API.md).
            AllowedAttendanceCategories = categories.Count > 0
                ? categories.Select(c => (AttendanceCategory)c).ToList()
                : Enum.GetValues<AttendanceCategory>(),
            HasReferencePhoto = !string.IsNullOrEmpty(e.ReferencePhotoPath)
        };
    }

    public static async Task<IReadOnlyList<int>> ManagersToNotifyAsync(IDbConnection cn, IDbTransaction? tx, int employeeId, CancellationToken ct) =>
        (await cn.QueryAsync<int>(new CommandDefinition("""
            SELECT m.EmployeeID FROM dbo.AppEmployee AS e JOIN dbo.AppEmployee AS m ON m.EmployeeID = e.ManagerEmployeeID
            WHERE e.EmployeeID = @employeeId AND m.IsActive = 1
            """, new { employeeId }, tx, cancellationToken: ct))).ToList();
}
