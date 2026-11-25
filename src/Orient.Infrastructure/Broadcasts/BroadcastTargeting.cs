using System.Data;
using Dapper;
using Orient.Contracts;
using Orient.Domain;

namespace Orient.Infrastructure.Broadcasts;

/// <summary>Result of resolving broadcast targets against the sender's broadcast scope.</summary>
/// <param name="Recipients">Active employees the targets resolve to (sender excluded).</param>
/// <param name="OutsideScope">Targets that contain employees outside the sender's scope (⇒ 403, never silently narrowed).</param>
public sealed record BroadcastResolution(IReadOnlyList<int> Recipients, IReadOnlyList<string> OutsideScope, IReadOnlyList<string> Invalid);

/// <summary>
/// Server-side recipient resolution (design §6): targets (All, Units, Departments, Roles, Employees, Groups) are expanded to
/// active employees and checked against the sender's broadcast scope:
/// broadcast.create.all ⇒ everyone; broadcast.create.dept ⇒ own department ∪ assigned departments/units (AppUserScopeAssignment);
/// broadcast.create.team ⇒ the reporting hierarchy below the sender (team). Several permissions ⇒ union.
/// </summary>
public static class BroadcastTargeting
{
    public static IReadOnlyList<string> AllowedKinds(IReadOnlySet<string> permissions)
    {
        if (permissions.Contains(Permissions.BroadcastCreateAll)) return BroadcastTargetKinds.Every;
        if (permissions.Contains(Permissions.BroadcastCreateDept))
            return new[] { BroadcastTargetKinds.Departments, BroadcastTargetKinds.Units, BroadcastTargetKinds.Employees, BroadcastTargetKinds.Groups };
        if (permissions.Contains(Permissions.BroadcastCreateTeam)) return new[] { BroadcastTargetKinds.Employees, BroadcastTargetKinds.Groups };
        return Array.Empty<string>();
    }

    /// <summary>Employees the sender may address; null = everyone (broadcast.create.all).</summary>
    public static async Task<HashSet<int>?> AllowedSetAsync(IDbConnection cn, IDbTransaction? tx, int senderId, IReadOnlySet<string> permissions, CancellationToken ct)
    {
        if (permissions.Contains(Permissions.BroadcastCreateAll)) return null;
        var set = new HashSet<int>();
        if (permissions.Contains(Permissions.BroadcastCreateDept))
            set.UnionWith(await cn.QueryAsync<int>(new CommandDefinition("""
                SELECT e.EmployeeID FROM dbo.AppEmployee AS e
                WHERE e.DepartmentID = (SELECT s.DepartmentID FROM dbo.AppEmployee AS s WHERE s.EmployeeID = @senderId)
                   OR EXISTS (SELECT 1 FROM dbo.AppUserScopeAssignment AS a WHERE a.EmployeeID = @senderId
                              AND ((a.ScopeType = 'D' AND a.ScopeID = e.DepartmentID) OR (a.ScopeType = 'U' AND a.ScopeID = e.UnitID)))
                """, new { senderId }, tx, cancellationToken: ct)));
        if (permissions.Contains(Permissions.BroadcastCreateTeam))
            set.UnionWith(await cn.QueryAsync<int>(new CommandDefinition("""
                WITH t AS (SELECT e.EmployeeID, 1 AS Depth FROM dbo.AppEmployee AS e WHERE e.ManagerEmployeeID = @senderId
                           UNION ALL
                           SELECT e.EmployeeID, t.Depth + 1 FROM dbo.AppEmployee AS e JOIN t ON e.ManagerEmployeeID = t.EmployeeID WHERE t.Depth < 100)
                SELECT DISTINCT EmployeeID FROM t
                """, new { senderId }, tx, cancellationToken: ct)));
        set.Remove(senderId);
        return set;
    }

    public static async Task<BroadcastResolution> ResolveAsync(IDbConnection cn, IDbTransaction? tx, int senderId, IReadOnlySet<string> permissions,
        IReadOnlyList<BroadcastTargetDto> targets, CancellationToken ct)
    {
        var allowedKinds = AllowedKinds(permissions);
        var allowed = await AllowedSetAsync(cn, tx, senderId, permissions, ct);
        var recipients = new HashSet<int>();
        var outside = new List<string>();
        var invalid = new List<string>();
        foreach (var t in targets)
        {
            var kind = BroadcastTargetKinds.Every.FirstOrDefault(k => string.Equals(k, t.Kind, StringComparison.OrdinalIgnoreCase));
            if (kind is null) { invalid.Add($"Unknown target kind '{t.Kind}'."); continue; }
            if (!allowedKinds.Contains(kind)) { outside.Add(kind); continue; }
            var ids = (t.Ids ?? Array.Empty<int>()).Distinct().ToList();
            if (kind != BroadcastTargetKinds.All && ids.Count == 0) { invalid.Add($"{kind}: at least one id is required."); continue; }
            if (ids.Count > 5000) { invalid.Add($"{kind}: too many ids."); continue; }
            var sql = kind switch
            {
                BroadcastTargetKinds.All => "SELECT EmployeeID FROM dbo.AppEmployee WHERE IsActive = 1",
                BroadcastTargetKinds.Departments => "SELECT EmployeeID FROM dbo.AppEmployee WHERE IsActive = 1 AND DepartmentID IN @ids",
                BroadcastTargetKinds.Units => "SELECT EmployeeID FROM dbo.AppEmployee WHERE IsActive = 1 AND UnitID IN @ids",
                BroadcastTargetKinds.Roles => """
                    SELECT DISTINCT e.EmployeeID FROM dbo.AppEmployee AS e JOIN dbo.AppUserRole AS ur ON ur.EmployeeID = e.EmployeeID
                    JOIN dbo.AppRole AS r ON r.RoleID = ur.RoleID AND r.IsActive = 1 WHERE e.IsActive = 1 AND ur.RoleID IN @ids
                    """,
                BroadcastTargetKinds.Employees => "SELECT EmployeeID FROM dbo.AppEmployee WHERE IsActive = 1 AND EmployeeID IN @ids",
                _ => """
                    SELECT DISTINCT e.EmployeeID FROM dbo.AppBroadcastGroupMember AS m JOIN dbo.AppBroadcastGroup AS g ON g.GroupID = m.GroupID AND g.IsActive = 1
                    JOIN dbo.AppEmployee AS e ON e.EmployeeID = m.EmployeeID WHERE e.IsActive = 1 AND m.GroupID IN @ids
                      AND (g.OwnerEmployeeID IS NULL OR g.OwnerEmployeeID = @senderId OR g.IsShared = 1)
                    """
            };
            var resolved = (await cn.QueryAsync<int>(new CommandDefinition(sql, new { ids, senderId }, tx, cancellationToken: ct))).ToHashSet();
            if (kind == BroadcastTargetKinds.Employees && resolved.Count < ids.Count)
                invalid.Add("Employees: unknown or inactive employee id(s): " + string.Join(", ", ids.Where(i => !resolved.Contains(i)).Take(20)));
            resolved.Remove(senderId);
            if (allowed is not null && resolved.Any(e => !allowed.Contains(e)))
            {
                outside.Add(kind == BroadcastTargetKinds.All ? kind : $"{kind} {string.Join(",", ids.Take(20))}");
                continue;
            }
            recipients.UnionWith(resolved);
        }
        return new BroadcastResolution(recipients.OrderBy(x => x).ToList(), outside, invalid);
    }
}
