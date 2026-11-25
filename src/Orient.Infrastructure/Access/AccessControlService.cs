using System.Data;
using System.Globalization;
using System.Text.Json;
using Dapper;
using Orient.Application.Abstractions;
using Orient.Application.Common;
using Orient.Application.Security;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Audit;
using Orient.Infrastructure.Data;

namespace Orient.Infrastructure.Access;

/// <summary>
/// Access control (design §1): the caller's own access snapshot + menu (GET access/me), user access administration (roles,
/// G/D overrides with expiry and mandatory reason, data-scope override and department/unit assignments), role permission
/// administration and the permission audit.
/// <para>Actor: <see cref="CallerContext"/> whose Permissions/DataScope come from <see cref="IPermissionResolver"/> (API: request
/// middleware; portal: <see cref="ActorFactory.ForPortalAsync"/>). Every change is checked server-side (H-01 rules), increments
/// AccessVersion (usp_AppAccess_Touch), evicts the in-process permission cache and is written to AppAuditEvent
/// (Module "Access" — this is the design's "AppPermissionAudit": old/new permission sets, actor, time, reason, IP, user agent).</para>
/// </summary>
public sealed class AccessControlService(IDbConnectionFactory factory, IPermissionResolver resolver, ISettingsProvider settings, IClock clock,
    IAuditEventWriter audit)
{
    public const int MaxReasonLength = 500;
    private static readonly string[] SelfProtected = { Permissions.AccessManage, Permissions.RoleManage };

    // ------------------------------------------------------------------ access/me
    public async Task<MyAccessResponse> GetMyAccessAsync(CallerContext caller, CancellationToken ct)
    {
        var access = await resolver.GetAsync(caller.EmployeeId, ct);
        var now = clock.UtcNow;
        var hours = Math.Clamp(await settings.GetIntAsync(SettingKeys.OfflinePermissionValidityHours, 72, caller.EmployeeId, ct), 1, 720);
        using var cn = await factory.OpenAsync(ct);
        var badges = new Dictionary<string, int?>
        {
            [MenuKeys.Inbox] = access.Has(Permissions.BroadcastView) ? await Broadcasts.BroadcastService.UnreadCountAsync(cn, caller.EmployeeId, ct) : null,
            [MenuKeys.LeaveApprovals] = access.Has(Permissions.LeaveApproveTeam) ? await Leave.LeaveService.PendingForApproverCountAsync(cn, caller.EmployeeId, ct) : null
        };
        var menu = MenuMap.VisibleFor(access.Permissions).Select(m => new MenuItemDto
        {
            Key = m.Key, TitleEn = m.TitleEn, TitleHi = m.TitleHi, Icon = m.Icon, Route = m.Route, Order = m.Order,
            Badge = badges.TryGetValue(m.Key, out var b) && b > 0 ? b : null
        }).ToList();
        var hash = access.PermissionsHash;
        var response = new MyAccessResponse
        {
            AccessVersion = access.AccessVersion, Permissions = access.Permissions.OrderBy(p => p, StringComparer.Ordinal).ToList(),
            DataScope = access.DataScope, Menu = menu, ValidUntilUtc = now.AddHours(hours), ServerTimeUtc = now, PermissionsHash = hash
        };
        if (caller.IsMobileSession())
        {
            // What this phone received (investigation aid). Keys only, no personal data.
            await cn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.AppDevicePermissionSnapshot SET AccessVersion = @ver, PermissionsHash = @hash, MenuJson = @menu, DownloadedUtc = @now
                WHERE EmployeeID = @emp AND DeviceID = @dev;
                IF @@ROWCOUNT = 0 AND EXISTS (SELECT 1 FROM dbo.AppDeviceRegistration WHERE DeviceID = @dev AND EmployeeID = @emp)
                    INSERT dbo.AppDevicePermissionSnapshot (EmployeeID, DeviceID, AccessVersion, PermissionsHash, MenuJson, DownloadedUtc)
                    VALUES (@emp, @dev, @ver, @hash, @menu, @now);
                """, new
            {
                emp = caller.EmployeeId, dev = caller.DeviceId, ver = access.AccessVersion, hash = Db.Ansi(hash, 64, true),
                menu = JsonSerializer.Serialize(menu.Select(m => m.Key)), now
            }, cancellationToken: ct));
        }
        return response;
    }

    // ------------------------------------------------------------------ helpers
    private sealed class TargetRow
    {
        public int EmployeeID { get; set; }
        public string EmployeeCode { get; set; } = "";
        public string FullName { get; set; } = "";
        public bool IsActive { get; set; }
        public string? DepartmentName { get; set; }
        public string? UnitName { get; set; }
        public int? AccessVersion { get; set; }
        public string? DataScopeOverride { get; set; }
    }

    private sealed class RoleRow
    {
        public int RoleID { get; set; }
        public string RoleName { get; set; } = "";
        public string DataScope { get; set; } = "self";
        public bool IsActive { get; set; }
    }

    private sealed class OverrideRow
    {
        public string PermissionCode { get; set; } = "";
        public string Effect { get; set; } = "";
        public DateTime? ExpiresUtc { get; set; }
        public string Reason { get; set; } = "";
        public int? CreatedByEmployeeID { get; set; }
        public string? CreatedByName { get; set; }
        public DateTime CreatedUtc { get; set; }
    }

    private static Task<bool> IsSuperAdminAsync(IDbConnection cn, IDbTransaction? tx, int employeeId, CancellationToken ct) =>
        cn.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.AppUserRole AS ur JOIN dbo.AppRole AS r ON r.RoleID = ur.RoleID
                                          JOIN dbo.AppEmployee AS e ON e.EmployeeID = ur.EmployeeID
                                          WHERE ur.EmployeeID = @employeeId AND r.RoleName = @name AND r.IsActive = 1 AND e.IsActive = 1)
                        THEN 1 ELSE 0 END AS BIT)
            """, new { employeeId, name = Roles.SuperAdmin }, tx, cancellationToken: ct));

    private static async Task<List<RoleGrant>> RoleGrantsAsync(IDbConnection cn, IDbTransaction? tx, int employeeId, CancellationToken ct)
    {
        var rows = await cn.QueryAsync<(int RoleID, string RoleName, string DataScope, bool IsActive, string? PermissionCode)>(new CommandDefinition("""
            SELECT r.RoleID, r.RoleName, r.DataScope, r.IsActive, p.PermissionCode
            FROM dbo.AppUserRole AS ur JOIN dbo.AppRole AS r ON r.RoleID = ur.RoleID
            LEFT JOIN dbo.AppRolePermission AS rp ON rp.RoleID = r.RoleID
            LEFT JOIN dbo.AppPermission AS p ON p.PermissionID = rp.PermissionID
            WHERE ur.EmployeeID = @employeeId
            """, new { employeeId }, tx, cancellationToken: ct));
        return rows.GroupBy(r => (r.RoleID, r.RoleName, r.DataScope, r.IsActive))
            .Select(g => new RoleGrant(g.Key.RoleName, g.Key.IsActive, g.Where(x => x.PermissionCode is not null).Select(x => x.PermissionCode!.Trim()).ToList(), g.Key.DataScope))
            .ToList();
    }

    private async Task EnsureManagerAsync(CallerContext caller, IDbConnection cn, IDbTransaction? tx, int targetId, CancellationToken ct)
    {
        if (!caller.Has(Permissions.AccessManage)) throw OrientApiException.Forbidden("Permission access.manage is required.");
        if (!await ScopeSql.CanSeeAsync(cn, tx, caller.EmployeeId, targetId, ct))
            throw OrientApiException.Forbidden("This employee is outside your data scope.");
    }

    // ------------------------------------------------------------------ GET access/users/{id}
    public async Task<UserAccessDto> GetUserAccessAsync(CallerContext caller, int employeeId, CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        var t = await LoadTargetAsync(cn, null, employeeId, ct) ?? throw OrientApiException.NotFound("Employee not found.");
        await EnsureManagerAsync(caller, cn, null, employeeId, ct);
        return await BuildUserAccessAsync(cn, t, ct);
    }

    private static Task<TargetRow?> LoadTargetAsync(IDbConnection cn, IDbTransaction? tx, int employeeId, CancellationToken ct, bool lockCredential = false) =>
        cn.QuerySingleOrDefaultAsync<TargetRow>(new CommandDefinition($"""
            SELECT e.EmployeeID, e.EmployeeCode, e.FullName, e.IsActive, d.DepartmentName, u.UnitName, c.AccessVersion, ds.DataScope AS DataScopeOverride
            FROM dbo.AppEmployee AS e
            LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
            LEFT JOIN dbo.AppUnit AS u ON u.UnitID = e.UnitID
            LEFT JOIN dbo.AppUserCredential AS c {(lockCredential ? "WITH (UPDLOCK, HOLDLOCK)" : "")} ON c.EmployeeID = e.EmployeeID
            LEFT JOIN dbo.AppUserDataScope AS ds ON ds.EmployeeID = e.EmployeeID
            WHERE e.EmployeeID = @employeeId
            """, new { employeeId }, tx, cancellationToken: ct));

    private async Task<UserAccessDto> BuildUserAccessAsync(IDbConnection cn, TargetRow t, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var roles = (await cn.QueryAsync<RoleRow>(new CommandDefinition("""
            SELECT r.RoleID, r.RoleName, r.DataScope, r.IsActive FROM dbo.AppUserRole AS ur JOIN dbo.AppRole AS r ON r.RoleID = ur.RoleID
            WHERE ur.EmployeeID = @id ORDER BY r.RoleName
            """, new { id = t.EmployeeID }, cancellationToken: ct))).ToList();
        var overrides = (await cn.QueryAsync<OverrideRow>(new CommandDefinition("""
            SELECT p.PermissionCode, o.Effect, o.ExpiresUtc, o.Reason, o.CreatedByEmployeeID, c.FullName AS CreatedByName, o.CreatedUtc
            FROM dbo.AppUserPermissionOverride AS o JOIN dbo.AppPermission AS p ON p.PermissionID = o.PermissionID
            LEFT JOIN dbo.AppEmployee AS c ON c.EmployeeID = o.CreatedByEmployeeID
            WHERE o.EmployeeID = @id ORDER BY p.PermissionCode
            """, new { id = t.EmployeeID }, cancellationToken: ct))).ToList();
        var assignments = (await cn.QueryAsync<ScopeAssignmentDto>(new CommandDefinition("""
            SELECT a.ScopeType, a.ScopeID AS ScopeId,
                   CASE a.ScopeType WHEN 'D' THEN (SELECT d.DepartmentName FROM dbo.AppDepartment AS d WHERE d.DepartmentID = a.ScopeID)
                                    ELSE (SELECT u.UnitName FROM dbo.AppUnit AS u WHERE u.UnitID = a.ScopeID) END AS Name
            FROM dbo.AppUserScopeAssignment AS a WHERE a.EmployeeID = @id ORDER BY a.ScopeType, a.ScopeID
            """, new { id = t.EmployeeID }, cancellationToken: ct))).ToList();
        var grants = await RoleGrantsAsync(cn, null, t.EmployeeID, ct);
        var ov = overrides.Select(o => new PermissionOverride(o.PermissionCode.Trim(), o.Effect, Db.Utc(o.ExpiresUtc))).ToList();
        var effective = await SqlPermissionResolver.LoadAsync(cn, t.EmployeeID, ct);
        return new UserAccessDto
        {
            EmployeeId = t.EmployeeID, EmployeeCode = t.EmployeeCode, FullName = t.FullName, Department = t.DepartmentName, Unit = t.UnitName, IsActive = t.IsActive,
            AccessVersion = t.AccessVersion ?? 0,
            Roles = roles.Select(r => new RoleRefDto { RoleId = r.RoleID, RoleName = r.RoleName, DataScope = r.DataScope, IsActive = r.IsActive }).ToList(),
            Overrides = overrides.Select(o => new PermissionOverrideDto
            {
                PermissionCode = o.PermissionCode.Trim(), Effect = o.Effect, ExpiresUtc = Db.Utc(o.ExpiresUtc), Reason = o.Reason, CreatedByEmployeeId = o.CreatedByEmployeeID,
                CreatedByName = o.CreatedByName, CreatedUtc = Db.Utc(o.CreatedUtc), IsExpired = o.ExpiresUtc is { } x && Db.Utc(x) <= now
            }).ToList(),
            DataScopeOverride = t.DataScopeOverride, EffectiveDataScope = effective.DataScope, ScopeAssignments = assignments,
            Permissions = EffectivePermissions.Explain(PermissionRegistry.All.Select(p => p.Code), grants, ov, now)
                .Select(s => new PermissionStateDto { Code = s.Code, Inherited = s.Inherited, Override = s.ActiveOverride, Effective = effective.Permissions.Contains(s.Code) }).ToList(),
            EffectivePermissions = effective.Permissions.OrderBy(p => p, StringComparer.Ordinal).ToList()
        };
    }

    // ------------------------------------------------------------------ PUT access/users/{id}
    public async Task<UpdateUserAccessResult> UpdateUserAccessAsync(CallerContext caller, int employeeId, UpdateUserAccessRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var reason = ValidateReason(req.Reason);
        var now = clock.UtcNow;
        var v = new Application.Validation.ValidationBuilder();
        var overrides = req.Overrides?.Where(o => o is not null).ToList();
        if (overrides is not null)
        {
            if (overrides.Count > PermissionRegistry.All.Count * 2) v.Add("overrides", "Too many overrides.");
            for (var i = 0; i < overrides.Count; i++)
            {
                var o = overrides[i];
                if (!PermissionRegistry.IsKnown(o.PermissionCode?.Trim())) v.Add($"overrides[{i}].permissionCode", "Unknown permission code.");
                if (!PermissionEffects.IsValid(o.Effect)) v.Add($"overrides[{i}].effect", "Must be G (grant) or D (deny).");
                if (o.ExpiresUtc is { } exp && exp <= now) v.Add($"overrides[{i}].expiresUtc", "Must be in the future.");
            }
            if (overrides.GroupBy(o => o.PermissionCode?.Trim()).Any(g => g.Count() > 1)) v.Add("overrides", "Each permission may appear only once.");
        }
        string? newScope = null;
        if (req.SetDataScope && req.DataScopeOverride is not null)
        {
            newScope = DataScopeRules.Normalize(req.DataScopeOverride);
            if (newScope is null) v.Add("dataScopeOverride", "Must be all, dept, team or self (or null to clear).");
        }
        var assignments = req.ScopeAssignments?.Where(a => a is not null).ToList();
        if (assignments is not null)
            for (var i = 0; i < assignments.Count; i++)
                if (!ScopeAssignmentTypes.IsValid(assignments[i].ScopeType) || assignments[i].ScopeId <= 0) v.Add($"scopeAssignments[{i}]", "ScopeType must be D or U and ScopeId positive.");
        v.ThrowIfAny();

        var result = await Db.InTransactionAsync(factory, async (cn, tx) =>
        {
            var target = await LoadTargetAsync(cn, tx, employeeId, ct, lockCredential: true) ?? throw OrientApiException.NotFound("Employee not found.");
            await EnsureManagerAsync(caller, cn, tx, employeeId, ct);
            var callerIsSuper = await IsSuperAdminAsync(cn, tx, caller.EmployeeId, ct);
            var targetIsSuper = await IsSuperAdminAsync(cn, tx, employeeId, ct);
            if (targetIsSuper && !callerIsSuper) throw OrientApiException.Forbidden("Only a SuperAdmin may change the access of a SuperAdmin.");
            if (req.ExpectedAccessVersion is { } expected && expected != (target.AccessVersion ?? 0))
                throw OrientApiException.Conflict("The access of this employee was changed by someone else. Reload and try again.",
                    ext: new Dictionary<string, object?> { ["accessVersion"] = target.AccessVersion ?? 0 });

            var callerAccess = await SqlPermissionResolver.LoadAsync(cn, caller.EmployeeId, ct, tx);
            var before = await SqlPermissionResolver.LoadAsync(cn, employeeId, ct, tx);
            var oldRoles = (await cn.QueryAsync<RoleRow>(new CommandDefinition("""
                SELECT r.RoleID, r.RoleName, r.DataScope, r.IsActive FROM dbo.AppUserRole AS ur JOIN dbo.AppRole AS r ON r.RoleID = ur.RoleID WHERE ur.EmployeeID = @id
                """, new { id = employeeId }, tx, cancellationToken: ct))).ToList();
            var oldOverrides = (await cn.QueryAsync<OverrideRow>(new CommandDefinition("""
                SELECT p.PermissionCode, o.Effect, o.ExpiresUtc, o.Reason FROM dbo.AppUserPermissionOverride AS o JOIN dbo.AppPermission AS p ON p.PermissionID = o.PermissionID
                WHERE o.EmployeeID = @id
                """, new { id = employeeId }, tx, cancellationToken: ct))).ToList();
            var oldAssignments = (await cn.QueryAsync<(string ScopeType, int ScopeID)>(new CommandDefinition(
                "SELECT ScopeType, ScopeID FROM dbo.AppUserScopeAssignment WHERE EmployeeID = @id", new { id = employeeId }, tx, cancellationToken: ct))).ToList();

            // ---- roles
            List<RoleRow>? newRoles = null;
            if (req.RoleIds is not null)
            {
                var ids = req.RoleIds.Distinct().ToList();
                newRoles = ids.Count == 0 ? new List<RoleRow>() : (await cn.QueryAsync<RoleRow>(new CommandDefinition(
                    "SELECT RoleID, RoleName, DataScope, IsActive FROM dbo.AppRole WHERE RoleID IN @ids", new { ids }, tx, cancellationToken: ct))).ToList();
                if (newRoles.Count != ids.Count) throw OrientApiException.Validation("roleIds", "Unknown role id.");
                var added = newRoles.Where(r => oldRoles.All(o => o.RoleID != r.RoleID)).ToList();
                var removed = oldRoles.Where(o => newRoles.All(r => r.RoleID != o.RoleID)).ToList();
                if (!callerIsSuper && added.Concat(removed).Any(r => r.RoleName == Roles.SuperAdmin))
                    throw OrientApiException.Forbidden("Only a SuperAdmin may assign or remove the SuperAdmin role.");
                if (added.Count > 0 && !callerIsSuper)
                {
                    var addedIds = added.Select(r => r.RoleID).ToList();
                    var codes = (await cn.QueryAsync<string>(new CommandDefinition("""
                        SELECT DISTINCT p.PermissionCode FROM dbo.AppRolePermission AS rp JOIN dbo.AppPermission AS p ON p.PermissionID = rp.PermissionID
                        WHERE rp.RoleID IN @addedIds
                        """, new { addedIds }, tx, cancellationToken: ct))).Select(c => c.Trim());
                    var notGrantable = EffectivePermissions.NotGrantable(codes, callerAccess.Permissions, false);
                    if (notGrantable.Count > 0)
                        throw new OrientApiException(403, ErrorCodes.Forbidden, "You cannot assign a role that carries permissions you do not hold yourself.",
                            extensions: new Dictionary<string, object?> { ["notGrantable"] = notGrantable });
                }
                if (removed.Any(r => r.RoleName == Roles.SuperAdmin) && await OtherActiveSuperAdminsAsync(cn, tx, employeeId, ct) == 0)
                    throw OrientApiException.Conflict("The last active SuperAdmin cannot lose the SuperAdmin role.");
            }

            // ---- overrides
            if (overrides is not null)
            {
                var grants = overrides.Where(o => o.Effect == PermissionEffects.Grant).Select(o => o.PermissionCode.Trim())
                    .Where(c => !oldOverrides.Any(x => x.PermissionCode.Trim() == c && x.Effect == PermissionEffects.Grant)).ToList();
                var notGrantable = EffectivePermissions.NotGrantable(grants, callerAccess.Permissions, callerIsSuper);
                if (notGrantable.Count > 0)
                    throw new OrientApiException(403, ErrorCodes.Forbidden, "You cannot grant permissions you do not hold yourself.",
                        extensions: new Dictionary<string, object?> { ["notGrantable"] = notGrantable });
                var protectedDenies = overrides.Where(o => o.Effect == PermissionEffects.Deny && SelfProtected.Contains(o.PermissionCode.Trim())).ToList();
                if (protectedDenies.Count > 0)
                {
                    if (employeeId == caller.EmployeeId)
                        throw OrientApiException.Forbidden("You cannot deny access.manage or role.manage to yourself.");
                    if (targetIsSuper && await OtherActiveSuperAdminsAsync(cn, tx, employeeId, ct) == 0)
                        throw OrientApiException.Conflict("access.manage / role.manage cannot be denied to the last active SuperAdmin.");
                }
            }

            // ---- scope
            if (req.SetDataScope && newScope is not null && !callerIsSuper && Rank(newScope) > Rank(callerAccess.DataScope))
                throw OrientApiException.Forbidden("You cannot give a data scope broader than your own.");
            if (assignments is not null && !callerIsSuper && callerAccess.DataScope != DataScopeRules.All
                && assignments.Any(a => !oldAssignments.Any(o => o.ScopeType == a.ScopeType && o.ScopeID == a.ScopeId)))
                throw OrientApiException.Forbidden("Only callers with the 'all' data scope may assign extra departments or units.");

            // ---- apply
            if (newRoles is not null)
            {
                var keep = newRoles.Select(r => r.RoleID).ToList();
                await cn.ExecuteAsync(new CommandDefinition(keep.Count == 0
                    ? "DELETE FROM dbo.AppUserRole WHERE EmployeeID = @id"
                    : "DELETE FROM dbo.AppUserRole WHERE EmployeeID = @id AND RoleID NOT IN @keep", new { id = employeeId, keep }, tx, cancellationToken: ct));
                foreach (var r in newRoles.Where(r => oldRoles.All(o => o.RoleID != r.RoleID)))
                    await cn.ExecuteAsync(new CommandDefinition(
                        "INSERT dbo.AppUserRole (EmployeeID, RoleID, AssignedByEmployeeID) VALUES (@id, @roleId, @by)",
                        new { id = employeeId, roleId = r.RoleID, by = caller.EmployeeId }, tx, cancellationToken: ct));
            }
            if (overrides is not null)
            {
                await cn.ExecuteAsync(new CommandDefinition("DELETE FROM dbo.AppUserPermissionOverride WHERE EmployeeID = @id", new { id = employeeId }, tx, cancellationToken: ct));
                foreach (var o in overrides)
                {
                    var prior = oldOverrides.FirstOrDefault(x => x.PermissionCode.Trim() == o.PermissionCode.Trim() && x.Effect == o.Effect && Db.Utc(x.ExpiresUtc) == o.ExpiresUtc);
                    await cn.ExecuteAsync(new CommandDefinition("""
                        INSERT dbo.AppUserPermissionOverride (EmployeeID, PermissionID, Effect, ExpiresUtc, Reason, CreatedByEmployeeID)
                        SELECT @id, p.PermissionID, @effect, @expires, @reason, @by FROM dbo.AppPermission AS p WHERE p.PermissionCode = @code
                        """, new
                    {
                        id = employeeId, effect = Db.Ansi(o.Effect, 1, true), expires = o.ExpiresUtc, reason = prior?.Reason ?? reason, by = caller.EmployeeId,
                        code = Db.Ansi(o.PermissionCode.Trim(), 64)
                    }, tx, cancellationToken: ct));
                }
            }
            if (req.SetDataScope)
                await cn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.AppUserDataScope SET DataScope = @scope, Reason = @reason, UpdatedByEmployeeID = @by, UpdatedUtc = SYSUTCDATETIME() WHERE EmployeeID = @id;
                    IF @@ROWCOUNT = 0 INSERT dbo.AppUserDataScope (EmployeeID, DataScope, Reason, UpdatedByEmployeeID) VALUES (@id, @scope, @reason, @by);
                    """, new { id = employeeId, scope = Db.Ansi(newScope, 10), reason, by = caller.EmployeeId }, tx, cancellationToken: ct));
            if (assignments is not null)
            {
                await cn.ExecuteAsync(new CommandDefinition("DELETE FROM dbo.AppUserScopeAssignment WHERE EmployeeID = @id", new { id = employeeId }, tx, cancellationToken: ct));
                foreach (var a in assignments.DistinctBy(a => (a.ScopeType, a.ScopeId)))
                    await cn.ExecuteAsync(new CommandDefinition("""
                        INSERT dbo.AppUserScopeAssignment (EmployeeID, ScopeType, ScopeID, Reason, CreatedByEmployeeID) VALUES (@id, @type, @scopeId, @reason, @by)
                        """, new { id = employeeId, type = Db.Ansi(a.ScopeType, 1, true), scopeId = a.ScopeId, reason, by = caller.EmployeeId }, tx, cancellationToken: ct));
            }

            await cn.ExecuteAsync(new CommandDefinition("dbo.usp_AppAccess_Touch", new { EmployeeID = employeeId, RoleID = (int?)null }, tx,
                commandType: CommandType.StoredProcedure, cancellationToken: ct));
            var after = await SqlPermissionResolver.LoadAsync(cn, employeeId, ct, tx);
            var gained = after.Permissions.Except(before.Permissions).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var lost = before.Permissions.Except(after.Permissions).OrderBy(x => x, StringComparer.Ordinal).ToList();

            await audit.WriteAsync(AuditEventEntry.For(caller, AuditModules.Access, "UserAccessChanged", "Employee",
                employeeId.ToString(CultureInfo.InvariantCulture), AuditEventCategory.Access,
                severity: gained.Any(c => PermissionRegistry.Find(c)?.IsSensitive == true) ? AuditEventSeverity.High : AuditEventSeverity.Warning) with
            {
                OldValue = new
                {
                    permissions = before.Permissions.OrderBy(x => x, StringComparer.Ordinal), dataScope = before.DataScope,
                    roles = oldRoles.Select(r => r.RoleName), overrides = oldOverrides.Select(o => new { code = o.PermissionCode.Trim(), effect = o.Effect, expiresUtc = Db.Utc(o.ExpiresUtc) }),
                    scopeOverride = target.DataScopeOverride, assignments = oldAssignments.Select(a => a.ScopeType + ":" + a.ScopeID)
                },
                NewValue = new
                {
                    permissions = after.Permissions.OrderBy(x => x, StringComparer.Ordinal), dataScope = after.DataScope,
                    roles = (newRoles ?? oldRoles).Select(r => r.RoleName),
                    overrides = overrides?.Select(o => new { code = o.PermissionCode.Trim(), effect = o.Effect, expiresUtc = o.ExpiresUtc }),
                    scopeOverride = req.SetDataScope ? newScope : target.DataScopeOverride,
                    assignments = assignments?.Select(a => a.ScopeType + ":" + a.ScopeId)
                },
                Metadata = new { reason, userAgent = caller.UserAgent, targetEmployeeId = employeeId, targetEmployeeCode = target.EmployeeCode, gained, lost }
            }, cn, tx, ct);

            var sensitiveGained = gained.Where(c => PermissionRegistry.Find(c)?.IsSensitive == true).ToList();
            if (sensitiveGained.Count > 0)
                await OpsWriter.RaiseAlertAsync(cn, tx, AlertType.PermissionEscalation, AlertSeverity.Warning,
                    $"PermissionEscalation:emp:{employeeId}:{now:yyyyMMddHHmmssfff}", "Sensitive permissions granted",
                    $"{target.FullName} ({target.EmployeeCode}) received {string.Join(", ", sensitiveGained)} from employee {caller.EmployeeCode}. Reason: {Db.Truncate(reason, 300)}",
                    employeeId, details: "Access-control change (review that it was intended)", ct: ct);

            var version = await cn.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT AccessVersion FROM dbo.AppUserCredential WHERE EmployeeID = @id",
                new { id = employeeId }, tx, cancellationToken: ct)) ?? 0;
            return new UpdateUserAccessResult { EmployeeId = employeeId, AccessVersion = version, EffectivePermissions = after.Permissions.OrderBy(x => x, StringComparer.Ordinal).ToList() };
        }, ct);
        resolver.Evict(employeeId);
        return result;
    }

    private static Task<int> OtherActiveSuperAdminsAsync(IDbConnection cn, IDbTransaction? tx, int exceptEmployeeId, CancellationToken ct) =>
        cn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(DISTINCT ur.EmployeeID) FROM dbo.AppUserRole AS ur
            JOIN dbo.AppRole AS r ON r.RoleID = ur.RoleID AND r.RoleName = @name AND r.IsActive = 1
            JOIN dbo.AppEmployee AS e ON e.EmployeeID = ur.EmployeeID AND e.IsActive = 1
            WHERE ur.EmployeeID <> @exceptEmployeeId
              AND EXISTS (SELECT 1 FROM dbo.fn_AppEffectivePermissions(ur.EmployeeID) AS f WHERE f.PermissionCode = 'access.manage')
              AND EXISTS (SELECT 1 FROM dbo.fn_AppEffectivePermissions(ur.EmployeeID) AS f WHERE f.PermissionCode = 'role.manage')
            """, new { name = Roles.SuperAdmin, exceptEmployeeId }, tx, cancellationToken: ct));

    private static int Rank(string? scope) => scope switch { DataScopeRules.All => 3, DataScopeRules.Dept => 2, DataScopeRules.Team => 1, _ => 0 };

    private static string ValidateReason(string? reason)
    {
        var r = reason?.Trim() ?? "";
        if (r.Length < 3) throw OrientApiException.Validation("reason", "A reason (at least 3 characters) is required.");
        if (r.Length > MaxReasonLength) throw OrientApiException.Validation("reason", $"At most {MaxReasonLength} characters.");
        return r;
    }

    // ------------------------------------------------------------------ roles
    public async Task<AccessRolesResponse> GetRolesAsync(CallerContext caller, CancellationToken ct)
    {
        if (!caller.HasAny(Permissions.AccessManage, Permissions.RoleManage)) throw OrientApiException.Forbidden("Permission access.manage or role.manage is required.");
        using var cn = await factory.OpenAsync(ct);
        var roles = (await cn.QueryAsync<(int RoleID, string RoleName, string? Description, string DataScope, bool IsActive, bool IsSystem, int HolderCount)>(new CommandDefinition("""
            SELECT r.RoleID, r.RoleName, r.Description, r.DataScope, r.IsActive, r.IsSystem,
                   (SELECT COUNT(*) FROM dbo.AppUserRole AS ur WHERE ur.RoleID = r.RoleID) AS HolderCount
            FROM dbo.AppRole AS r ORDER BY r.RoleName
            """, cancellationToken: ct))).ToList();
        var perms = (await cn.QueryAsync<(int RoleID, string PermissionCode)>(new CommandDefinition("""
            SELECT rp.RoleID, p.PermissionCode FROM dbo.AppRolePermission AS rp JOIN dbo.AppPermission AS p ON p.PermissionID = rp.PermissionID
            """, cancellationToken: ct))).ToLookup(x => x.RoleID, x => x.PermissionCode.Trim());
        return new AccessRolesResponse
        {
            Roles = roles.Select(r => new RoleDto
            {
                RoleId = r.RoleID, RoleName = r.RoleName, Description = r.Description, DataScope = r.DataScope, IsActive = r.IsActive, IsSystem = r.IsSystem,
                HolderCount = r.HolderCount, Permissions = perms[r.RoleID].OrderBy(x => x, StringComparer.Ordinal).ToList()
            }).ToList(),
            Catalogue = PermissionRegistry.All.OrderBy(p => p.SortOrder).Select(p => new PermissionInfoDto
            {
                Code = p.Code, DisplayName = p.DisplayName, Module = p.Module, ActionName = p.ActionName, IsSensitive = p.IsSensitive, IsMobileFeature = p.IsMobileFeature, SortOrder = p.SortOrder
            }).ToList()
        };
    }

    public async Task<RoleDto> UpdateRolePermissionsAsync(CallerContext caller, int roleId, UpdateRolePermissionsRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        if (!caller.Has(Permissions.RoleManage)) throw OrientApiException.Forbidden("Permission role.manage is required.");
        var reason = ValidateReason(req.Reason);
        var codes = (req.Permissions ?? Array.Empty<string>()).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Distinct(StringComparer.Ordinal).ToList();
        var unknown = codes.Where(c => !PermissionRegistry.IsKnown(c)).ToList();
        if (unknown.Count > 0) throw OrientApiException.Validation("permissions", "Unknown permission code(s): " + string.Join(", ", unknown));

        var dto = await Db.InTransactionAsync(factory, async (cn, tx) =>
        {
            var role = await cn.QuerySingleOrDefaultAsync<RoleRow>(new CommandDefinition(
                "SELECT RoleID, RoleName, DataScope, IsActive FROM dbo.AppRole WITH (UPDLOCK, HOLDLOCK) WHERE RoleID = @roleId", new { roleId }, tx, cancellationToken: ct))
                ?? throw OrientApiException.NotFound("Role not found.");
            var callerIsSuper = await IsSuperAdminAsync(cn, tx, caller.EmployeeId, ct);
            if (role.RoleName == Roles.SuperAdmin && !callerIsSuper) throw OrientApiException.Forbidden("Only a SuperAdmin may change the SuperAdmin role.");
            var old = (await cn.QueryAsync<string>(new CommandDefinition("""
                SELECT p.PermissionCode FROM dbo.AppRolePermission AS rp JOIN dbo.AppPermission AS p ON p.PermissionID = rp.PermissionID WHERE rp.RoleID = @roleId
                """, new { roleId }, tx, cancellationToken: ct))).Select(c => c.Trim()).ToHashSet(StringComparer.Ordinal);
            var added = codes.Where(c => !old.Contains(c)).ToList();
            var removed = old.Where(c => !codes.Contains(c)).OrderBy(c => c, StringComparer.Ordinal).ToList();
            var callerAccess = await SqlPermissionResolver.LoadAsync(cn, caller.EmployeeId, ct, tx);
            var notGrantable = EffectivePermissions.NotGrantable(added, callerAccess.Permissions, callerIsSuper);
            if (notGrantable.Count > 0)
                throw new OrientApiException(403, ErrorCodes.Forbidden, "You cannot add permissions you do not hold yourself.",
                    extensions: new Dictionary<string, object?> { ["notGrantable"] = notGrantable });
            if (role.RoleName == Roles.SuperAdmin && removed.Any(c => SelfProtected.Contains(c)))
                throw OrientApiException.Conflict("access.manage and role.manage cannot be removed from the SuperAdmin role.");
            var callerHoldsRole = await cn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM dbo.AppUserRole WHERE EmployeeID = @me AND RoleID = @roleId", new { me = caller.EmployeeId, roleId }, tx, cancellationToken: ct)) > 0;
            if (callerHoldsRole && removed.Contains(Permissions.RoleManage))
                throw OrientApiException.Forbidden("You cannot remove role.manage from a role you hold yourself.");

            if (removed.Count > 0)
                await cn.ExecuteAsync(new CommandDefinition("""
                    DELETE rp FROM dbo.AppRolePermission AS rp JOIN dbo.AppPermission AS p ON p.PermissionID = rp.PermissionID
                    WHERE rp.RoleID = @roleId AND p.PermissionCode IN @removed
                    """, new { roleId, removed }, tx, cancellationToken: ct));
            foreach (var c in added)
                await cn.ExecuteAsync(new CommandDefinition("""
                    INSERT dbo.AppRolePermission (RoleID, PermissionID) SELECT @roleId, p.PermissionID FROM dbo.AppPermission AS p WHERE p.PermissionCode = @c
                    """, new { roleId, c = Db.Ansi(c, 64) }, tx, cancellationToken: ct));
            await cn.ExecuteAsync(new CommandDefinition("UPDATE dbo.AppRole SET UpdatedUtc = SYSUTCDATETIME() WHERE RoleID = @roleId", new { roleId }, tx, cancellationToken: ct));
            await cn.ExecuteAsync(new CommandDefinition("dbo.usp_AppAccess_Touch", new { EmployeeID = (int?)null, RoleID = roleId }, tx,
                commandType: CommandType.StoredProcedure, cancellationToken: ct));
            await audit.WriteAsync(AuditEventEntry.For(caller, AuditModules.Access, "RolePermissionsChanged", "Role", roleId.ToString(CultureInfo.InvariantCulture),
                AuditEventCategory.Access, severity: added.Any(c => PermissionRegistry.Find(c)?.IsSensitive == true) ? AuditEventSeverity.High : AuditEventSeverity.Warning) with
            {
                OldValue = new { role = role.RoleName, permissions = old.OrderBy(x => x, StringComparer.Ordinal) },
                NewValue = new { role = role.RoleName, permissions = codes.OrderBy(x => x, StringComparer.Ordinal) },
                Metadata = new { reason, userAgent = caller.UserAgent, added, removed }
            }, cn, tx, ct);
            return new RoleDto
            {
                RoleId = role.RoleID, RoleName = role.RoleName, DataScope = role.DataScope, IsActive = role.IsActive,
                Permissions = codes.OrderBy(x => x, StringComparer.Ordinal).ToList()
            };
        }, ct);
        resolver.EvictAll();
        return dto;
    }

    // ------------------------------------------------------------------ audit
    private sealed class AuditRow
    {
        public long AuditEventID { get; set; }
        public DateTime ServerReceivedTimeUtc { get; set; }
        public int? EmployeeID { get; set; }
        public string? ActorName { get; set; }
        public string ActionName { get; set; } = "";
        public string? EntityType { get; set; }
        public string? EntityID { get; set; }
        public string? TargetName { get; set; }
        public string? OldValueJson { get; set; }
        public string? NewValueJson { get; set; }
        public string? AdditionalMetadata { get; set; }
        public string? IPAddress { get; set; }
    }

    /// <summary>Permission audit (access.manage). Employee-targeted entries are limited to the caller's scope.</summary>
    public async Task<IReadOnlyList<AccessAuditEntryDto>> GetAuditAsync(CallerContext caller, int? employeeId, DateTime? fromUtc, DateTime? toUtc, CancellationToken ct)
    {
        if (!caller.Has(Permissions.AccessManage)) throw OrientApiException.Forbidden("Permission access.manage is required.");
        using var cn = await factory.OpenAsync(ct);
        if (employeeId is { } e && !await ScopeSql.CanSeeAsync(cn, null, caller.EmployeeId, e, ct))
            throw OrientApiException.Forbidden("This employee is outside your data scope.");
        var to = toUtc ?? clock.UtcNow;
        var from = fromUtc ?? to.AddDays(-90);
        var rows = await cn.QueryAsync<AuditRow>(new CommandDefinition("""
            SELECT TOP (500) a.AuditEventID, a.ServerReceivedTimeUtc, a.EmployeeID, actor.FullName AS ActorName, a.ActionName, a.EntityType, a.EntityID,
                   CASE WHEN a.EntityType = 'Employee' THEN target.FullName WHEN a.EntityType = 'Role' THEN r.RoleName END AS TargetName,
                   a.OldValueJson, a.NewValueJson, a.AdditionalMetadata, a.IPAddress
            FROM dbo.AppAuditEvent AS a
            LEFT JOIN dbo.AppEmployee AS actor ON actor.EmployeeID = a.EmployeeID
            LEFT JOIN dbo.AppEmployee AS target ON a.EntityType = 'Employee' AND target.EmployeeID = TRY_CONVERT(INT, a.EntityID)
            LEFT JOIN dbo.AppRole AS r ON a.EntityType = 'Role' AND r.RoleID = TRY_CONVERT(INT, a.EntityID)
            WHERE a.ModuleName = 'Access' AND a.ActionName IN ('UserAccessChanged', 'RolePermissionsChanged') AND a.EventResult = 'Success'
              AND a.ServerReceivedTimeUtc >= @from AND a.ServerReceivedTimeUtc <= @to
              AND (@employeeId IS NULL OR (a.EntityType = 'Employee' AND a.EntityID = @employeeIdText))
              AND (a.EntityType <> 'Employee' OR TRY_CONVERT(INT, a.EntityID) IN (SELECT x.EmployeeID FROM dbo.fn_AppAccessibleEmployees(@me) AS x) OR TRY_CONVERT(INT, a.EntityID) = @me)
            ORDER BY a.AuditEventID DESC
            """, new { from, to, employeeId, employeeIdText = employeeId?.ToString(CultureInfo.InvariantCulture), me = caller.EmployeeId }, cancellationToken: ct));
        return rows.Select(r =>
        {
            string? reason = null, ua = null;
            try
            {
                if (r.AdditionalMetadata is { Length: > 0 } m)
                {
                    using var doc = JsonDocument.Parse(m);
                    if (doc.RootElement.TryGetProperty("reason", out var re)) reason = re.GetString();
                    if (doc.RootElement.TryGetProperty("userAgent", out var u)) ua = u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                }
            }
            catch (JsonException) { /* metadata is always written by this service; ignore foreign rows */ }
            return new AccessAuditEntryDto
            {
                Id = r.AuditEventID, AtUtc = Db.Utc(r.ServerReceivedTimeUtc), ActorEmployeeId = r.EmployeeID, ActorName = r.ActorName,
                TargetEmployeeId = r.EntityType == "Employee" && int.TryParse(r.EntityID, out var t) ? t : null, TargetName = r.TargetName,
                Action = r.ActionName, Details = Db.Truncate($"old: {r.OldValueJson} new: {r.NewValueJson}", 8000), Reason = reason, IpAddress = r.IPAddress, UserAgent = ua
            };
        }).ToList();
    }
}
