using System.Data;
using Dapper;
using Orient.Admin.Data;
using Orient.Admin.Security;
using Orient.Application.Abstractions;
using Orient.Domain;
using Orient.Infrastructure.Core;

namespace Orient.Admin.Services;

public sealed record IssuedPassword(int EmployeeId, string EmployeeCode, string FullName, string TemporaryPassword, string Reason);

/// <summary>
/// Employee lifecycle: create (CSPRNG temporary password shown once, MustChangePassword = 1), edit, roles (no privilege escalation),
/// reporting locations + allowed attendance categories, deactivate/reactivate (tokens revoked), password reset. All audited.
/// </summary>
public sealed class EmployeeService(Db db, PortalAudit audit, ICurrentUser me, IPasswordHasher hasher, ISettingsProvider settings, IScopeResolver scopes,
    Orient.Infrastructure.Access.IPermissionResolver? resolver = null)
{
    /// <summary>Design §1.4: role / department / manager / active changes increment the employee's AccessVersion (same transaction).</summary>
    private static Task TouchAccessAsync(IDbConnection cn, IDbTransaction tx, int id, CancellationToken ct) =>
        cn.ExecuteAsync(new CommandDefinition("dbo.usp_AppAccess_Touch", new { EmployeeID = id, RoleID = (int?)null }, tx,
            commandType: CommandType.StoredProcedure, cancellationToken: ct));

    public async Task<IssuedPassword> CreateAsync(EmployeeForm f, bool canAssignRoles, CancellationToken ct)
    {
        await ValidateAsync(f, canAssignRoles, ct);
        var minLength = await settings.GetIntAsync(SettingKeys.PasswordMinLength, 8, null, ct);
        // Default temporary password (Orient@123) with forced change on first sign-in; random fallback if policy is stricter.
        var temp = TemporaryPassword.ForNewUser(minLength, f.EmployeeCode);
        var hash = hasher.Hash(temp);
        try
        {
            return await db.InTransactionAsync(async (cn, tx) =>
            {
                var id = await cn.ExecuteScalarAsync<int>(new CommandDefinition(@"
INSERT dbo.AppEmployee (EmployeeCode, FullName, FullNameHindi, DepartmentID, Designation, Mobile, Email, ManagerEmployeeID, PreferredLanguage,
       IsFieldEmployee, IsActive, DateOfJoiningLocal, CreatedByEmployeeID)
VALUES (@EmployeeCode, @FullName, @FullNameHindi, @DepartmentID, @Designation, @Mobile, @Email, @ManagerEmployeeID, @PreferredLanguage,
       @IsFieldEmployee, 1, @DateOfJoiningLocal, @me);
SELECT CAST(SCOPE_IDENTITY() AS INT);", Params(f), tx, cancellationToken: ct));
                await cn.ExecuteAsync(new CommandDefinition(@"
INSERT dbo.AppUserCredential (EmployeeID, PasswordHash, MustChangePassword, IsPortalUser, IsMobileUser) VALUES (@id, @hash, 1, @IsPortalUser, @IsMobileUser);
INSERT dbo.AppPasswordHistory (EmployeeID, PasswordHash, ChangeReason, ChangedByEmployeeID) VALUES (@id, @hash, 'Initial', @me);",
                    new { id, hash, f.IsPortalUser, f.IsMobileUser, me = me.EmployeeId }, tx, cancellationToken: ct));

                var roles = f.RoleIds.Count > 0 && canAssignRoles ? f.RoleIds
                    : (await cn.QueryAsync<int>(new CommandDefinition("SELECT RoleID FROM dbo.AppRole WHERE RoleName = @r", new { r = Roles.Employee }, tx, cancellationToken: ct))).ToList();
                await SetRolesAsync(cn, tx, id, roles, ct);
                await SetLocationsAsync(cn, tx, id, f, ct);
                var snapshot = Snapshot(f, roles);
                await audit.WriteAsync(cn, tx, "EmployeeCreated", "AppEmployee", id, null, snapshot, ct);
                return new IssuedPassword(id, f.EmployeeCode.Trim(), f.FullName.Trim(), temp, "Initial");
            }, ct);
        }
        catch (Exception ex) when (SqlErrorClassifier.IsUniqueViolation(ex))
        {
            throw new ReviewException($"Employee code '{f.EmployeeCode}' already exists.");
        }
    }

    public async Task UpdateAsync(EmployeeForm f, bool canAssignRoles, CancellationToken ct)
    {
        var id = f.EmployeeID ?? throw new ReviewException("Employee id missing.");
        await ValidateAsync(f, canAssignRoles, ct);
        if (id == me.EmployeeId && !f.IsActive) throw new ReviewException("You cannot deactivate your own account.");
        try
        {
            await db.InTransactionAsync(async (cn, tx) =>
            {
                var old = await LoadSnapshotAsync(cn, tx, id, ct) ?? throw new ReviewException("Employee not found.");
                if (id != me.EmployeeId) await EnsureCanManageAsync(cn, tx, id, ct);
                var p = Params(f);
                p.Add("id", id);
                await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppEmployee SET EmployeeCode = @EmployeeCode, FullName = @FullName, FullNameHindi = @FullNameHindi, DepartmentID = @DepartmentID,
       Designation = @Designation, Mobile = @Mobile, Email = @Email, ManagerEmployeeID = @ManagerEmployeeID, PreferredLanguage = @PreferredLanguage,
       IsFieldEmployee = @IsFieldEmployee, DateOfJoiningLocal = @DateOfJoiningLocal, UpdatedUtc = SYSUTCDATETIME(), UpdatedByEmployeeID = @me
WHERE EmployeeID = @id;
UPDATE dbo.AppUserCredential SET IsPortalUser = @IsPortalUser, IsMobileUser = @IsMobileUser, UpdatedUtc = SYSUTCDATETIME(),
       SecurityStamp = CASE WHEN IsPortalUser <> @IsPortalUser THEN NEWID() ELSE SecurityStamp END
WHERE EmployeeID = @id;", p, tx, cancellationToken: ct));

                List<int> roles = old.RoleIds;
                if (canAssignRoles && id != me.EmployeeId)
                {
                    roles = f.RoleIds;
                    await SetRolesAsync(cn, tx, id, roles, ct);
                }
                await SetLocationsAsync(cn, tx, id, f, ct);
                if (old.IsActive != f.IsActive) await SetActiveInternalAsync(cn, tx, id, f.IsActive, ct);
                if (old.IsActive != f.IsActive || old.DepartmentID != f.DepartmentID || old.ManagerEmployeeID != f.ManagerEmployeeID
                    || !old.RoleIds.OrderBy(x => x).SequenceEqual(roles.Distinct().OrderBy(x => x)))
                    await TouchAccessAsync(cn, tx, id, ct);
                await audit.WriteAsync(cn, tx, "EmployeeUpdated", "AppEmployee", id, Snapshot(old, old.RoleIds), Snapshot(f, roles), ct);
            }, ct);
            resolver?.Evict(id);
        }
        catch (Exception ex) when (SqlErrorClassifier.IsUniqueViolation(ex))
        {
            throw new ReviewException($"Employee code '{f.EmployeeCode}' already exists.");
        }
    }

    public async Task SetActiveAsync(int id, bool active, string reason, CancellationToken ct)
    {
        if (id == me.EmployeeId) throw new ReviewException("You cannot change the status of your own account.");
        reason = (reason ?? "").Trim();
        if (reason.Length < 3) throw new ReviewException("A reason is required.");
        await db.InTransactionAsync(async (cn, tx) =>
        {
            var was = await cn.ExecuteScalarAsync<bool?>(new CommandDefinition("SELECT IsActive FROM dbo.AppEmployee WHERE EmployeeID = @id", new { id }, tx, cancellationToken: ct))
                      ?? throw new ReviewException("Employee not found.");
            await EnsureCanManageAsync(cn, tx, id, ct);
            await SetActiveInternalAsync(cn, tx, id, active, ct);
            await TouchAccessAsync(cn, tx, id, ct);
            await audit.WriteAsync(cn, tx, active ? "EmployeeReactivated" : "EmployeeDeactivated", "AppEmployee", id,
                new { IsActive = was }, new { IsActive = active, Reason = reason }, ct);
        }, ct);
        resolver?.Evict(id);
    }

    /// <summary>
    /// Anti-escalation guard (security review H-01): the caller may only modify, (de)activate or reset the password of an
    /// employee who is inside the caller's data scope AND whose effective permissions are a subset of the caller's.
    /// Only a SuperAdmin may act on another SuperAdmin.
    /// </summary>
    private async Task EnsureCanManageAsync(IDbConnection cn, IDbTransaction tx, int targetId, CancellationToken ct)
    {
        if (!await scopes.CanAccessEmployeeAsync(targetId, ct))
            throw new ReviewException("This employee is outside your data scope.");
        // Role grants ∪ grant overrides ∪ current effective permissions (fn_AppEffectivePermissions) — a user-level 'G' override must
        // not let a lesser administrator take over the account (design §1.2 H-01 subset rule).
        var target = (await cn.QueryAsync<(string RoleName, string? PermissionCode)>(new CommandDefinition(@"
SELECT r.RoleName, p.PermissionCode
FROM dbo.AppUserRole AS ur
JOIN dbo.AppRole AS r ON r.RoleID = ur.RoleID
LEFT JOIN dbo.AppRolePermission AS rp ON rp.RoleID = r.RoleID
LEFT JOIN dbo.AppPermission AS p ON p.PermissionID = rp.PermissionID
WHERE ur.EmployeeID = @targetId
UNION
SELECT N'', p.PermissionCode FROM dbo.AppUserPermissionOverride AS o JOIN dbo.AppPermission AS p ON p.PermissionID = o.PermissionID
WHERE o.EmployeeID = @targetId AND o.Effect = 'G' AND (o.ExpiresUtc IS NULL OR o.ExpiresUtc > SYSUTCDATETIME())
UNION
SELECT N'', f.PermissionCode FROM dbo.fn_AppEffectivePermissions(@targetId) AS f", new { targetId }, tx, cancellationToken: ct))).ToList();
        if (target.Any(t => t.RoleName == Roles.SuperAdmin) && !me.IsSuperAdmin)
            throw new ReviewException("Only a SuperAdmin can manage a SuperAdmin account.");
        // mobile.use and the self-service set (own attendance, own leave, own salary slips … — design §1.1) grant no authority over
        // other people, so they are not compared (otherwise an HR manager could not reset an ordinary employee's password).
        var missing = target.Where(t => t.PermissionCode is not null && t.PermissionCode.Trim() != Permissions.MobileUse
                                        && !Permissions.SelfService.Contains(t.PermissionCode.Trim()) && !me.Has(t.PermissionCode.Trim()))
                            .Select(t => t.PermissionCode!.Trim()).Distinct().ToList();
        if (missing.Count > 0 && !me.IsSuperAdmin)
            throw new ReviewException("This employee has permissions you do not hold (" + string.Join(", ", missing) + "); ask a higher administrator.");
    }

    private async Task SetActiveInternalAsync(IDbConnection cn, IDbTransaction tx, int id, bool active, CancellationToken ct)
    {
        await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppEmployee SET IsActive = @active, DeactivatedUtc = CASE WHEN @active = 1 THEN NULL ELSE SYSUTCDATETIME() END,
       UpdatedUtc = SYSUTCDATETIME(), UpdatedByEmployeeID = @me WHERE EmployeeID = @id;
UPDATE dbo.AppUserCredential SET SecurityStamp = NEWID(), UpdatedUtc = SYSUTCDATETIME() WHERE EmployeeID = @id;",
            new { id, active, me = me.EmployeeId }, tx, cancellationToken: ct));
        if (!active)
            await cn.ExecuteAsync(new CommandDefinition("dbo.usp_AppRefreshToken_RevokeAll", new { EmployeeID = id, Reason = "AdminRevoked" }, tx,
                commandType: CommandType.StoredProcedure, cancellationToken: ct));
    }

    /// <summary>Admin password reset: new CSPRNG temporary password, MustChangePassword = 1, tokens revoked, lockout cleared.</summary>
    public async Task<IssuedPassword> ResetPasswordAsync(int id, string reason, long? resetRequestId, CancellationToken ct)
    {
        reason = (reason ?? "").Trim();
        if (reason.Length < 3) throw new ReviewException("A reason is required.");
        if (id == me.EmployeeId) throw new ReviewException("Use 'Change password' for your own account.");
        var minLength = await settings.GetIntAsync(SettingKeys.PasswordMinLength, 8, id, ct);
        // Reset to the default temporary password (Orient@123), MustChangePassword = 1; random fallback if policy is stricter.
        var temp = TemporaryPassword.ForNewUser(minLength);
        var hash = hasher.Hash(temp);
        return await db.InTransactionAsync(async (cn, tx) =>
        {
            var emp = await cn.QuerySingleOrDefaultAsync<(string Code, string Name, bool HasCred)>(new CommandDefinition(
                "SELECT e.EmployeeCode, e.FullName, CAST(CASE WHEN c.EmployeeID IS NULL THEN 0 ELSE 1 END AS BIT) FROM dbo.AppEmployee AS e LEFT JOIN dbo.AppUserCredential AS c ON c.EmployeeID = e.EmployeeID WHERE e.EmployeeID = @id",
                new { id }, tx, cancellationToken: ct));
            if (emp == default) throw new ReviewException("Employee not found.");
            await EnsureCanManageAsync(cn, tx, id, ct);
            if (!emp.HasCred)
                await cn.ExecuteAsync(new CommandDefinition("INSERT dbo.AppUserCredential (EmployeeID, PasswordHash, MustChangePassword) VALUES (@id, @hash, 1)",
                    new { id, hash }, tx, cancellationToken: ct));
            await AccountRepository.SetPasswordAsync(cn, tx, id, hash, true, 0, "AdminReset", me.EmployeeId, ct);
            if (resetRequestId is not null)
                await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppPasswordResetRequest SET Status = 2, HandledByEmployeeID = @me, HandledUtc = SYSUTCDATETIME(), Remarks = @reason
WHERE PasswordResetRequestID = @resetRequestId AND Status = 1", new { me = me.EmployeeId, reason, resetRequestId }, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "PasswordReset", "AppUserCredential", id, null,
                new { Reason = reason, MustChangePassword = true, ResetRequestId = resetRequestId, TokensRevoked = true }, ct);
            return new IssuedPassword(id, emp.Code, emp.Name, temp, "AdminReset");
        }, ct);
    }

    public async Task RejectResetRequestAsync(long requestId, string remarks, CancellationToken ct)
    {
        remarks = (remarks ?? "").Trim();
        if (remarks.Length < 3) throw new ReviewException("Remarks are required.");
        await db.InTransactionAsync(async (cn, tx) =>
        {
            var n = await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppPasswordResetRequest SET Status = 3, HandledByEmployeeID = @me, HandledUtc = SYSUTCDATETIME(), Remarks = @remarks
WHERE PasswordResetRequestID = @requestId AND Status = 1", new { me = me.EmployeeId, remarks, requestId }, tx, cancellationToken: ct));
            if (n == 0) throw new ReviewException("Request not found or already handled.");
            await audit.WriteAsync(cn, tx, "PasswordResetRequestRejected", "AppPasswordResetRequest", requestId, new { Status = "Pending" }, new { Status = "Rejected", Remarks = remarks }, ct);
        }, ct);
    }

    // ------------------------------------------------------------------ helpers
    private async Task ValidateAsync(EmployeeForm f, bool canAssignRoles, CancellationToken ct)
    {
        f.EmployeeCode = f.EmployeeCode.Trim();
        f.FullName = f.FullName.Trim();
        if (f.ManagerEmployeeID is not null && f.ManagerEmployeeID == f.EmployeeID) throw new ReviewException("An employee cannot be their own manager.");
        if (f.PrimaryLocationId is not null && !f.LocationIds.Contains(f.PrimaryLocationId.Value)) f.LocationIds.Add(f.PrimaryLocationId.Value);
        if (f.Categories.Any(c => c is < 1 or > 5)) throw new ReviewException("Invalid attendance category.");

        var scope = await scopes.GetAsync(ct);
        // The resulting employee must stay inside the editor's data scope.
        switch (scope.Kind)
        {
            case "dept" when f.DepartmentID != scope.DepartmentId:
                throw new ReviewException("You can only manage employees of your own department.");
            case "team" when f.ManagerEmployeeID is null || !(scope.EmployeeIds?.Contains(f.ManagerEmployeeID.Value) ?? false):
                throw new ReviewException("The manager must be you or a member of your team.");
            case "self":
                throw new ReviewException("Your data scope does not allow managing other employees.");
        }
        if (f.ManagerEmployeeID is not null && !await scopes.CanAccessEmployeeAsync(f.ManagerEmployeeID.Value, ct) && scope.Kind != "all")
            throw new ReviewException("The selected manager is outside your data scope.");

        if (canAssignRoles && f.RoleIds.Count > 0)
        {
            using var cn = await db.OpenAsync(ct);
            var roles = (await cn.QueryAsync<(int RoleID, string RoleName, string DataScope)>(new CommandDefinition(
                "SELECT RoleID, RoleName, DataScope FROM dbo.AppRole WHERE RoleID IN @ids AND IsActive = 1", new { ids = f.RoleIds }, cancellationToken: ct))).ToList();
            if (roles.Count != f.RoleIds.Distinct().Count()) throw new ReviewException("One or more roles are invalid or inactive.");
            if (!me.IsSuperAdmin)
            {
                if (roles.Any(r => r.RoleName == Roles.SuperAdmin)) throw new ReviewException("Only a SuperAdmin can grant the SuperAdmin role.");
                var perms = (await cn.QueryAsync<string>(new CommandDefinition(@"
SELECT DISTINCT p.PermissionCode FROM dbo.AppRolePermission AS rp JOIN dbo.AppPermission AS p ON p.PermissionID = rp.PermissionID WHERE rp.RoleID IN @ids",
                    new { ids = f.RoleIds }, cancellationToken: ct))).ToList();
                var mine = me.Permissions;
                var extra = perms.Where(p => !mine.Contains(p)).ToList();
                if (extra.Count > 0) throw new ReviewException("You cannot grant permissions you do not hold yourself: " + string.Join(", ", extra));
                if (roles.Any(r => DataScope.Rank(r.DataScope) > DataScope.Rank(me.DataScope)))
                    throw new ReviewException("You cannot grant a role with a wider data scope than your own.");
            }
        }
    }

    private async Task SetRolesAsync(IDbConnection cn, IDbTransaction tx, int id, IReadOnlyCollection<int> roleIds, CancellationToken ct)
    {
        await cn.ExecuteAsync(new CommandDefinition("DELETE FROM dbo.AppUserRole WHERE EmployeeID = @id" + (roleIds.Count > 0 ? " AND RoleID NOT IN @roleIds" : ""),
            new { id, roleIds }, tx, cancellationToken: ct));
        foreach (var r in roleIds.Distinct())
            await cn.ExecuteAsync(new CommandDefinition(
                "IF NOT EXISTS (SELECT 1 FROM dbo.AppUserRole WHERE EmployeeID = @id AND RoleID = @r) INSERT dbo.AppUserRole (EmployeeID, RoleID, AssignedByEmployeeID) VALUES (@id, @r, @me)",
                new { id, r, me = me.EmployeeId }, tx, cancellationToken: ct));
    }

    private async Task SetLocationsAsync(IDbConnection cn, IDbTransaction tx, int id, EmployeeForm f, CancellationToken ct)
    {
        var locs = f.LocationIds.Distinct().ToList();
        await cn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM dbo.AppEmployeeLocation WHERE EmployeeID = @id" + (locs.Count > 0 ? " AND ReportingLocationID NOT IN @locs" : "") + ";" +
            "UPDATE dbo.AppEmployeeLocation SET IsPrimary = 0 WHERE EmployeeID = @id;",
            new { id, locs }, tx, cancellationToken: ct));
        foreach (var l in locs)
            await cn.ExecuteAsync(new CommandDefinition(@"
IF NOT EXISTS (SELECT 1 FROM dbo.AppEmployeeLocation WHERE EmployeeID = @id AND ReportingLocationID = @l)
    INSERT dbo.AppEmployeeLocation (EmployeeID, ReportingLocationID, IsPrimary, CreatedByEmployeeID) VALUES (@id, @l, 0, @me);",
                new { id, l, me = me.EmployeeId }, tx, cancellationToken: ct));
        var primary = f.PrimaryLocationId ?? (locs.Count == 1 ? locs[0] : null);
        if (primary is not null)
            await cn.ExecuteAsync(new CommandDefinition("UPDATE dbo.AppEmployeeLocation SET IsPrimary = 1 WHERE EmployeeID = @id AND ReportingLocationID = @primary",
                new { id, primary }, tx, cancellationToken: ct));

        var cats = f.Categories.Distinct().ToList();
        await cn.ExecuteAsync(new CommandDefinition("DELETE FROM dbo.AppEmployeeAttendanceCategory WHERE EmployeeID = @id" + (cats.Count > 0 ? " AND Category NOT IN @cats" : ""),
            new { id, cats }, tx, cancellationToken: ct));
        foreach (var c in cats)
            await cn.ExecuteAsync(new CommandDefinition(
                "IF NOT EXISTS (SELECT 1 FROM dbo.AppEmployeeAttendanceCategory WHERE EmployeeID = @id AND Category = @c) INSERT dbo.AppEmployeeAttendanceCategory (EmployeeID, Category) VALUES (@id, @c)",
                new { id, c }, tx, cancellationToken: ct));
    }

    private DynamicParameters Params(EmployeeForm f)
    {
        var p = new DynamicParameters();
        p.Add("EmployeeCode", f.EmployeeCode); p.Add("FullName", f.FullName); p.Add("FullNameHindi", Blank(f.FullNameHindi));
        p.Add("DepartmentID", f.DepartmentID); p.Add("Designation", Blank(f.Designation)); p.Add("Mobile", Blank(f.Mobile)); p.Add("Email", Blank(f.Email));
        p.Add("ManagerEmployeeID", f.ManagerEmployeeID); p.Add("PreferredLanguage", f.PreferredLanguage is "hi" or "hi-Latn" ? f.PreferredLanguage : "en");
        p.Add("IsFieldEmployee", f.IsFieldEmployee); p.Add("DateOfJoiningLocal", f.DateOfJoiningLocal?.Date);
        p.Add("IsPortalUser", f.IsPortalUser); p.Add("IsMobileUser", f.IsMobileUser); p.Add("me", me.EmployeeId);
        return p;
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static async Task<EmployeeForm?> LoadSnapshotAsync(IDbConnection cn, IDbTransaction tx, int id, CancellationToken ct)
    {
        var f = await cn.QuerySingleOrDefaultAsync<EmployeeForm>(new CommandDefinition(@"
SELECT e.EmployeeID, e.EmployeeCode, e.FullName, e.FullNameHindi, e.DepartmentID, e.Designation, e.Mobile, e.Email, e.ManagerEmployeeID, e.PreferredLanguage,
       e.IsFieldEmployee, e.DateOfJoiningLocal, e.IsActive, ISNULL(c.IsPortalUser, 0) AS IsPortalUser, ISNULL(c.IsMobileUser, 0) AS IsMobileUser
FROM dbo.AppEmployee AS e WITH (UPDLOCK) LEFT JOIN dbo.AppUserCredential AS c ON c.EmployeeID = e.EmployeeID WHERE e.EmployeeID = @id", new { id }, tx, cancellationToken: ct));
        if (f is null) return null;
        f.RoleIds = (await cn.QueryAsync<int>(new CommandDefinition("SELECT RoleID FROM dbo.AppUserRole WHERE EmployeeID = @id", new { id }, tx, cancellationToken: ct))).ToList();
        f.LocationIds = (await cn.QueryAsync<int>(new CommandDefinition("SELECT ReportingLocationID FROM dbo.AppEmployeeLocation WHERE EmployeeID = @id", new { id }, tx, cancellationToken: ct))).ToList();
        f.Categories = (await cn.QueryAsync<byte>(new CommandDefinition("SELECT Category FROM dbo.AppEmployeeAttendanceCategory WHERE EmployeeID = @id", new { id }, tx, cancellationToken: ct))).ToList();
        return f;
    }

    private static object Snapshot(EmployeeForm f, IEnumerable<int> roles) => new
    {
        f.EmployeeCode, f.FullName, f.FullNameHindi, f.DepartmentID, f.Designation, f.Mobile, f.Email, f.ManagerEmployeeID, f.PreferredLanguage,
        f.IsFieldEmployee, f.DateOfJoiningLocal, f.IsPortalUser, f.IsMobileUser, f.IsActive, RoleIds = roles.OrderBy(x => x).ToArray(),
        LocationIds = f.LocationIds.OrderBy(x => x).ToArray(), f.PrimaryLocationId, Categories = f.Categories.OrderBy(x => x).ToArray()
    };
}
