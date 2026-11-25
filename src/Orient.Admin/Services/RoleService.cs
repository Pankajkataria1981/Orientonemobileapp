using Dapper;
using Orient.Admin.Data;
using Orient.Admin.Security;
using Orient.Domain;
using Orient.Infrastructure.Core;

namespace Orient.Admin.Services;

/// <summary>
/// Roles CRUD. System roles cannot be renamed or deactivated. The permission matrix is saved through the shared
/// AccessControlService.UpdateRolePermissionsAsync (H-01 rules, AccessVersion, cache eviction, AppAuditEvent); changes are effective
/// immediately in this portal (IPermissionResolver) and within 30 s in the API.
/// </summary>
public sealed class RoleService(Db db, PortalAudit audit, ICurrentUser me, Orient.Infrastructure.Access.IPermissionResolver resolver)
{
    public async Task<int> SaveRoleAsync(RoleForm f, CancellationToken ct)
    {
        if (!me.IsSuperAdmin && DataScope.Rank(f.DataScope) > DataScope.Rank(me.DataScope))
            throw new ReviewException("You cannot create a role with a wider data scope than your own.");
        try
        {
            var savedId = await db.InTransactionAsync(async (cn, tx) =>
            {
                if (f.RoleID is null)
                {
                    var id = await cn.ExecuteScalarAsync<int>(new CommandDefinition(@"
INSERT dbo.AppRole (RoleName, Description, DataScope, IsSystem, IsActive) VALUES (@RoleName, @Description, @DataScope, 0, @IsActive);
SELECT CAST(SCOPE_IDENTITY() AS INT);", new { RoleName = f.RoleName.Trim(), f.Description, f.DataScope, f.IsActive }, tx, cancellationToken: ct));
                    await audit.WriteAsync(cn, tx, "RoleCreated", "AppRole", id, null, new { f.RoleName, f.Description, f.DataScope, f.IsActive }, ct);
                    return id;
                }
                var old = await cn.QuerySingleOrDefaultAsync<RoleForm>(new CommandDefinition(
                    "SELECT RoleID, RoleName, Description, DataScope, IsSystem, IsActive FROM dbo.AppRole WITH (UPDLOCK) WHERE RoleID = @RoleID", new { f.RoleID }, tx, cancellationToken: ct))
                    ?? throw new ReviewException("Role not found.");
                if (old.IsSystem)
                {
                    if (!string.Equals(old.RoleName, f.RoleName.Trim(), StringComparison.Ordinal)) throw new ReviewException("System roles cannot be renamed.");
                    if (!f.IsActive) throw new ReviewException("System roles cannot be deactivated.");
                    if (old.RoleName == Roles.SuperAdmin && f.DataScope != "all") throw new ReviewException("SuperAdmin must keep data scope 'all'.");
                }
                await cn.ExecuteAsync(new CommandDefinition(
                    "UPDATE dbo.AppRole SET RoleName = @RoleName, Description = @Description, DataScope = @DataScope, IsActive = @IsActive, UpdatedUtc = SYSUTCDATETIME() WHERE RoleID = @RoleID",
                    new { f.RoleID, RoleName = f.RoleName.Trim(), f.Description, f.DataScope, f.IsActive }, tx, cancellationToken: ct));
                await audit.WriteAsync(cn, tx, "RoleUpdated", "AppRole", f.RoleID,
                    new { old.RoleName, old.Description, old.DataScope, old.IsActive }, new { f.RoleName, f.Description, f.DataScope, f.IsActive }, ct);
                if (old.DataScope != f.DataScope || old.IsActive != f.IsActive)
                    await cn.ExecuteAsync(new CommandDefinition("dbo.usp_AppAccess_Touch", new { EmployeeID = (int?)null, f.RoleID }, tx,
                        commandType: System.Data.CommandType.StoredProcedure, cancellationToken: ct));
                return f.RoleID.Value;
            }, ct);
            resolver.EvictAll();   // role scope / active flag changes affect every holder
            return savedId;
        }
        catch (Exception ex) when (SqlErrorClassifier.IsUniqueViolation(ex)) { throw new ReviewException("A role with this name already exists."); }
    }
}
