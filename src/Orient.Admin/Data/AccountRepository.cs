using System.Data;
using Dapper;

namespace Orient.Admin.Data;

public sealed class LoginRow
{
    public int EmployeeID { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public int? DepartmentID { get; set; }
    public bool IsActive { get; set; }
    public string? PasswordHash { get; set; }
    public bool? IsPortalUser { get; set; }
    public bool? MustChangePassword { get; set; }
    public DateTime? PasswordExpiresUtc { get; set; }
    public DateTime? LockoutEndUtc { get; set; }
    public Guid? SecurityStamp { get; set; }
}

public sealed class AccessRow
{
    public List<(string Role, string Scope)> Roles { get; } = new();
    public HashSet<string> Permissions { get; } = new(StringComparer.Ordinal);
}

public sealed class FailedLoginResult
{
    public int FailedCount { get; set; }
    public bool IsLockedOut { get; set; }
    public DateTime? LockoutEndUtc { get; set; }
    public int? RemainingAttempts { get; set; }
}

public sealed class AccountRepository(Db db)
{
    public async Task<LoginRow?> GetByCodeAsync(string code, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return await cn.QuerySingleOrDefaultAsync<LoginRow>(new CommandDefinition(Select + " WHERE e.EmployeeCode = @code", new { code }, cancellationToken: ct));
    }

    public async Task<LoginRow?> GetByIdAsync(int employeeId, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return await cn.QuerySingleOrDefaultAsync<LoginRow>(new CommandDefinition(Select + " WHERE e.EmployeeID = @employeeId", new { employeeId }, cancellationToken: ct));
    }

    private const string Select = @"
SELECT e.EmployeeID, e.EmployeeCode, e.FullName, e.DepartmentID, e.IsActive,
       c.PasswordHash, c.IsPortalUser, c.MustChangePassword, c.PasswordExpiresUtc, c.LockoutEndUtc, c.SecurityStamp
FROM dbo.AppEmployee AS e
LEFT JOIN dbo.AppUserCredential AS c ON c.EmployeeID = e.EmployeeID";

    public async Task<AccessRow> GetAccessAsync(int employeeId, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        using var multi = await cn.QueryMultipleAsync(new CommandDefinition(@"
SELECT r.RoleName, r.DataScope FROM dbo.AppUserRole AS ur JOIN dbo.AppRole AS r ON r.RoleID = ur.RoleID
WHERE ur.EmployeeID = @employeeId AND r.IsActive = 1;
SELECT DISTINCT p.PermissionCode FROM dbo.AppUserRole AS ur
JOIN dbo.AppRole AS r ON r.RoleID = ur.RoleID AND r.IsActive = 1
JOIN dbo.AppRolePermission AS rp ON rp.RoleID = r.RoleID
JOIN dbo.AppPermission AS p ON p.PermissionID = rp.PermissionID
WHERE ur.EmployeeID = @employeeId;", new { employeeId }, cancellationToken: ct));
        var access = new AccessRow();
        foreach (var r in await multi.ReadAsync<(string RoleName, string DataScope)>()) access.Roles.Add((r.RoleName, r.DataScope));
        foreach (var p in await multi.ReadAsync<string>()) access.Permissions.Add(p);
        return access;
    }

    public async Task InsertLoginAuditAsync(string code, byte result, int? employeeId, string? ip, string? ua, string? details, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        await cn.ExecuteAsync(new CommandDefinition("dbo.usp_AppLoginAudit_Insert", new
        {
            EmployeeCodeEntered = code.Length > 30 ? code[..30] : code,
            Channel = "portal",
            Result = result,
            EmployeeID = employeeId,
            IpAddress = ip,
            UserAgent = ua,
            Details = details
        }, commandType: CommandType.StoredProcedure, cancellationToken: ct));
    }

    public async Task<FailedLoginResult> RecordFailedAsync(int employeeId, string? ip, string? ua, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return await cn.QuerySingleAsync<FailedLoginResult>(new CommandDefinition("dbo.usp_AppEmployee_RecordFailedLogin",
            new { EmployeeID = employeeId, Channel = "portal", IpAddress = ip, UserAgent = ua },
            commandType: CommandType.StoredProcedure, cancellationToken: ct));
    }

    public async Task RecordSuccessAsync(int employeeId, byte result, string? ip, string? ua, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        await cn.ExecuteAsync(new CommandDefinition("dbo.usp_AppEmployee_RecordSuccessfulLogin",
            new { EmployeeID = employeeId, Channel = "portal", IpAddress = ip, UserAgent = ua, Result = result },
            commandType: CommandType.StoredProcedure, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<string>> GetRecentHashesAsync(int employeeId, int depth, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<string>(new CommandDefinition(
            "SELECT TOP (@depth) PasswordHash FROM dbo.AppPasswordHistory WHERE EmployeeID = @employeeId ORDER BY PasswordHistoryID DESC",
            new { employeeId, depth }, cancellationToken: ct))).ToList();
    }

    public async Task RehashAsync(int employeeId, string newHash, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        await cn.ExecuteAsync(new CommandDefinition(
            "UPDATE dbo.AppUserCredential SET PasswordHash = @newHash, UpdatedUtc = SYSUTCDATETIME() WHERE EmployeeID = @employeeId",
            new { employeeId, newHash }, cancellationToken: ct));
    }

    /// <summary>Sets a new password hash, writes history, rotates the security stamp and revokes refresh tokens.</summary>
    public static async Task<Guid> SetPasswordAsync(IDbConnection cn, IDbTransaction tx, int employeeId, string hash, bool mustChange,
        int expiryDays, string reason, int? changedBy, CancellationToken ct)
    {
        var stamp = Guid.NewGuid();
        await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppUserCredential
   SET PasswordHash = @hash, MustChangePassword = @mustChange, PasswordChangedUtc = SYSUTCDATETIME(),
       PasswordExpiresUtc = CASE WHEN @expiryDays > 0 AND @mustChange = 0 THEN DATEADD(DAY, @expiryDays, SYSUTCDATETIME()) END,
       FailedCount = 0, LockoutEndUtc = NULL, SecurityStamp = @stamp, UpdatedUtc = SYSUTCDATETIME()
 WHERE EmployeeID = @employeeId;
INSERT dbo.AppPasswordHistory (EmployeeID, PasswordHash, ChangeReason, ChangedByEmployeeID) VALUES (@employeeId, @hash, @reason, @changedBy);",
            new { employeeId, hash, mustChange, expiryDays, stamp, reason, changedBy }, tx, cancellationToken: ct));
        await cn.ExecuteAsync(new CommandDefinition("dbo.usp_AppRefreshToken_RevokeAll",
            new { EmployeeID = employeeId, Reason = reason == "Change" ? "PasswordChanged" : "AdminRevoked" }, tx,
            commandType: CommandType.StoredProcedure, cancellationToken: ct));
        return stamp;
    }
}
