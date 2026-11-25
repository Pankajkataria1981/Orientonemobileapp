using System.ComponentModel.DataAnnotations;
using Dapper;

namespace Orient.Admin.Data;

public sealed class RoleForm
{
    public int? RoleID { get; set; }
    [Required, StringLength(50), RegularExpression("^[A-Za-z0-9_\\- ]+$", ErrorMessage = "Role name: letters, digits, space, - and _")] public string RoleName { get; set; } = "";
    [StringLength(300)] public string? Description { get; set; }
    [Required, RegularExpression("^(all|dept|team|self)$")] public string DataScope { get; set; } = "self";
    public bool IsSystem { get; set; }
    public bool IsActive { get; set; } = true;
    public int Users { get; set; }
    public int PermissionCount { get; set; }
}

public sealed class PermissionRow
{
    public int PermissionID { get; set; }
    public string PermissionCode { get; set; } = "";
    public string Category { get; set; } = "";
    public string? Description { get; set; }
}

public sealed class RoleRepository(Db db)
{
    public async Task<IReadOnlyList<RoleForm>> RolesAsync(CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<RoleForm>(new CommandDefinition(@"
SELECT r.RoleID, r.RoleName, r.Description, r.DataScope, r.IsSystem, r.IsActive,
       (SELECT COUNT(*) FROM dbo.AppUserRole AS ur JOIN dbo.AppEmployee AS e ON e.EmployeeID = ur.EmployeeID WHERE ur.RoleID = r.RoleID AND e.IsActive = 1) AS Users,
       (SELECT COUNT(*) FROM dbo.AppRolePermission AS rp WHERE rp.RoleID = r.RoleID) AS PermissionCount
FROM dbo.AppRole AS r ORDER BY r.IsSystem DESC, r.RoleName", cancellationToken: ct))).ToList();
    }

    public async Task<RoleForm?> RoleAsync(int id, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return await cn.QuerySingleOrDefaultAsync<RoleForm>(new CommandDefinition(
            "SELECT RoleID, RoleName, Description, DataScope, IsSystem, IsActive FROM dbo.AppRole WHERE RoleID = @id", new { id }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<PermissionRow>> PermissionsAsync(CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<PermissionRow>(new CommandDefinition(
            "SELECT PermissionID, PermissionCode, Category, Description FROM dbo.AppPermission ORDER BY Category, PermissionCode", cancellationToken: ct))).ToList();
    }

    public async Task<HashSet<(int RoleID, int PermissionID)>> MatrixAsync(CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<(int, int)>(new CommandDefinition("SELECT RoleID, PermissionID FROM dbo.AppRolePermission", cancellationToken: ct))).ToHashSet();
    }
}
