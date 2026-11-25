using System.Security.Claims;
using Dapper;
using Orient.Admin.Data;

namespace Orient.Admin.Security;

/// <summary>
/// Row-level data scope of the viewer (design §1.3). Single source of truth: <c>dbo.fn_AppAccessibleEmployees(@viewer)</c>
/// (effective scope = the user's AppUserDataScope override, else the broadest of the active roles; plus assigned departments/units):
/// <c>all</c> organisation, <c>dept</c> own department (+ self), <c>team</c> the whole reporting hierarchy below the viewer (+ self),
/// <c>self</c> own records only. A <c>dept</c> viewer with extra department/unit assignments is treated as an explicit employee set
/// (<see cref="Kind"/> = "team") so that department-only shortcuts never hide or widen anything.
/// Every employee-related query adds <see cref="Sql"/> for its employee column.
/// </summary>
public sealed class DataScope
{
    public string Kind { get; }
    public int ViewerEmployeeId { get; }
    public int? DepartmentId { get; }
    /// <summary>Employees visible to the viewer (from fn_AppAccessibleEmployees) for every kind except "all".</summary>
    public IReadOnlyList<int>? EmployeeIds { get; }
    private readonly HashSet<int>? _set;

    public DataScope(string kind, int viewer, int? departmentId, IReadOnlyList<int>? employeeIds)
    {
        Kind = kind; ViewerEmployeeId = viewer; DepartmentId = departmentId; EmployeeIds = employeeIds;
        _set = employeeIds is null ? null : new HashSet<int>(employeeIds);
    }

    public bool IsAll => Kind == "all";

    /// <summary>SQL predicate restricting <paramref name="employeeIdColumn"/> to the scope. Call <see cref="AddTo"/> on the same parameters.</summary>
    public string Sql(string employeeIdColumn) => Kind == "all"
        ? "1 = 1"
        : $"{employeeIdColumn} IN (SELECT sae.EmployeeID FROM dbo.fn_AppAccessibleEmployees(@ScopeViewerId) AS sae)";

    public DynamicParameters AddTo(DynamicParameters p)
    {
        if (Kind != "all") p.Add("ScopeViewerId", ViewerEmployeeId);
        return p;
    }

    /// <summary>In-memory check for already loaded rows.</summary>
    public bool Allows(int employeeId, int? employeeDepartmentId) => Kind switch
    {
        "all" => true,
        _ when _set is not null => _set.Contains(employeeId),
        "dept" => DepartmentId is not null && employeeDepartmentId == DepartmentId,
        _ => employeeId == ViewerEmployeeId
    };

    public static int Rank(string scope) => scope switch { "all" => 4, "dept" => 3, "team" => 2, _ => 1 };
}

public interface IScopeResolver
{
    Task<DataScope> GetAsync(CancellationToken ct = default);
    Task<DataScope> ResolveAsync(ClaimsPrincipal principal, CancellationToken ct = default);
    /// <summary>True when the employee exists and is inside the viewer's scope.</summary>
    Task<bool> CanAccessEmployeeAsync(int employeeId, CancellationToken ct = default);
}

/// <summary>Resolves the viewer's scope from the CURRENT DB state (IPermissionResolver + fn_AppAccessibleEmployees), once per request.</summary>
public sealed class ScopeResolver(IHttpContextAccessor accessor, Db db, Orient.Infrastructure.Access.IPermissionResolver resolver) : IScopeResolver
{
    private DataScope? _cached;

    public async Task<DataScope> GetAsync(CancellationToken ct = default)
    {
        if (_cached is not null) return _cached;
        var principal = accessor.HttpContext?.User ?? new ClaimsPrincipal();
        _cached = await ResolveAsync(principal, ct);
        return _cached;
    }

    public async Task<DataScope> ResolveAsync(ClaimsPrincipal principal, CancellationToken ct = default)
    {
        var me = ClaimReader.EmployeeId(principal);
        var access = await resolver.GetAsync(me, ct);
        var kind = access.IsActive ? access.DataScope : "self";
        using var cn = await db.OpenAsync(ct);
        var info = await cn.QuerySingleOrDefaultAsync<(int? DepartmentID, int Assignments)>(new CommandDefinition(@"
SELECT e.DepartmentID, (SELECT COUNT(*) FROM dbo.AppUserScopeAssignment AS a WHERE a.EmployeeID = e.EmployeeID) AS Assignments
FROM dbo.AppEmployee AS e WHERE e.EmployeeID = @me", new { me }, cancellationToken: ct));
        if (kind is not ("all" or "dept" or "team")) kind = "self";
        if (kind == "dept" && info.Assignments > 0) kind = "team";
        IReadOnlyList<int>? ids = null;
        if (kind != "all")
            ids = (await cn.QueryAsync<int>(new CommandDefinition(
                "SELECT EmployeeID FROM dbo.fn_AppAccessibleEmployees(@me)", new { me }, cancellationToken: ct))).ToList();
        return new DataScope(kind, me, info.DepartmentID, ids);
    }

    public async Task<bool> CanAccessEmployeeAsync(int employeeId, CancellationToken ct = default)
    {
        var scope = await GetAsync(ct);
        if (!scope.IsAll) return scope.Allows(employeeId, null);
        using var cn = await db.OpenAsync(ct);
        return await cn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM dbo.AppEmployee AS e WHERE e.EmployeeID = @id", new { id = employeeId }, cancellationToken: ct)) > 0;
    }
}
