namespace Orient.Contracts;

// ------------------------------- Access control (ENTERPRISE_MODULES_DESIGN §1) -------------------------------

/// <summary>One entry of the dynamic mobile menu (keys: Orient.Domain.MenuKeys).</summary>
public sealed record MenuItemDto
{
    public string Key { get; init; } = "";
    public string TitleEn { get; init; } = "";
    public string TitleHi { get; init; } = "";
    public string Icon { get; init; } = "";
    public string Route { get; init; } = "";
    public int Order { get; init; }
    /// <summary>Optional counter (e.g. pending approvals, unread messages). Null = no badge.</summary>
    public int? Badge { get; init; }
}

/// <summary>GET access/me — what the calling employee may do right now (server-resolved, not token claims).</summary>
public sealed record MyAccessResponse
{
    public int AccessVersion { get; init; }
    public IReadOnlyList<string> Permissions { get; init; } = Array.Empty<string>();
    /// <summary>Effective data scope: all | dept | team | self.</summary>
    public string DataScope { get; init; } = "self";
    public IReadOnlyList<MenuItemDto> Menu { get; init; } = Array.Empty<MenuItemDto>();
    /// <summary>Offline the app may use this snapshot until this time (now + OfflinePermissionValidityHours).</summary>
    public DateTime ValidUntilUtc { get; init; }
    public DateTime ServerTimeUtc { get; init; }
    /// <summary>Lower-case hex SHA-256 of the sorted permission codes (AppDevicePermissionSnapshot.PermissionsHash).</summary>
    public string? PermissionsHash { get; init; }
}

/// <summary>Permission catalogue entry (from Orient.Domain.PermissionRegistry / AppPermission).</summary>
public sealed record PermissionInfoDto
{
    public string Code { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Module { get; init; } = "";
    public string ActionName { get; init; } = "";
    public bool IsSensitive { get; init; }
    public bool IsMobileFeature { get; init; }
    public int SortOrder { get; init; }
}

public sealed record RoleRefDto
{
    public int RoleId { get; init; }
    public string RoleName { get; init; } = "";
    public string DataScope { get; init; } = "self";
    public bool IsActive { get; init; } = true;
}

public sealed record RoleDto
{
    public int RoleId { get; init; }
    public string RoleName { get; init; } = "";
    public string? Description { get; init; }
    public string DataScope { get; init; } = "self";
    public bool IsActive { get; init; } = true;
    public bool IsSystem { get; init; }
    public int HolderCount { get; init; }
    public IReadOnlyList<string> Permissions { get; init; } = Array.Empty<string>();
}

/// <summary>GET access/roles.</summary>
public sealed record AccessRolesResponse
{
    public IReadOnlyList<RoleDto> Roles { get; init; } = Array.Empty<RoleDto>();
    public IReadOnlyList<PermissionInfoDto> Catalogue { get; init; } = Array.Empty<PermissionInfoDto>();
}

/// <summary>PUT access/roles/{roleId}/permissions (role.manage). Replaces the role's permission set.</summary>
public sealed record UpdateRolePermissionsRequest
{
    public IReadOnlyList<string> Permissions { get; init; } = Array.Empty<string>();
    public string Reason { get; init; } = "";
}

/// <summary>A per-user grant ('G') or deny ('D') override (AppUserPermissionOverride).</summary>
public sealed record PermissionOverrideDto
{
    public string PermissionCode { get; init; } = "";
    /// <summary>"G" grant or "D" deny (Orient.Domain.PermissionEffects).</summary>
    public string Effect { get; init; } = "";
    public DateTime? ExpiresUtc { get; init; }
    public string Reason { get; init; } = "";
    public int? CreatedByEmployeeId { get; init; }
    public string? CreatedByName { get; init; }
    public DateTime? CreatedUtc { get; init; }
    /// <summary>True when ExpiresUtc has passed (kept for history, no longer effective).</summary>
    public bool IsExpired { get; init; }
}

/// <summary>Extra department ('D') or unit ('U') the user may see (AppUserScopeAssignment).</summary>
public sealed record ScopeAssignmentDto
{
    /// <summary>"D" department or "U" unit (Orient.Domain.ScopeAssignmentTypes).</summary>
    public string ScopeType { get; init; } = "";
    public int ScopeId { get; init; }
    public string? Name { get; init; }
}

/// <summary>Per-permission state for the portal matrix.</summary>
public sealed record PermissionStateDto
{
    public string Code { get; init; } = "";
    /// <summary>Granted through an active role.</summary>
    public bool Inherited { get; init; }
    /// <summary>"G", "D" or null for an active (unexpired) override.</summary>
    public string? Override { get; init; }
    public bool Effective { get; init; }
}

/// <summary>GET access/users/{employeeId} (access.manage).</summary>
public sealed record UserAccessDto
{
    public int EmployeeId { get; init; }
    public string EmployeeCode { get; init; } = "";
    public string FullName { get; init; } = "";
    public string? Department { get; init; }
    public string? Unit { get; init; }
    public bool IsActive { get; init; }
    public int AccessVersion { get; init; }
    public IReadOnlyList<RoleRefDto> Roles { get; init; } = Array.Empty<RoleRefDto>();
    public IReadOnlyList<PermissionOverrideDto> Overrides { get; init; } = Array.Empty<PermissionOverrideDto>();
    /// <summary>AppUserDataScope.DataScope; null = scope comes from the roles.</summary>
    public string? DataScopeOverride { get; init; }
    public string EffectiveDataScope { get; init; } = "self";
    public IReadOnlyList<ScopeAssignmentDto> ScopeAssignments { get; init; } = Array.Empty<ScopeAssignmentDto>();
    public IReadOnlyList<PermissionStateDto> Permissions { get; init; } = Array.Empty<PermissionStateDto>();
    public IReadOnlyList<string> EffectivePermissions { get; init; } = Array.Empty<string>();
}

public sealed record PermissionOverrideInput
{
    public string PermissionCode { get; init; } = "";
    /// <summary>"G" or "D".</summary>
    public string Effect { get; init; } = "";
    public DateTime? ExpiresUtc { get; init; }
}

/// <summary>
/// PUT access/users/{employeeId} (access.manage). A null collection/field means "unchanged"; a non-null collection
/// replaces the current set. Reason is mandatory and audited.
/// </summary>
public sealed record UpdateUserAccessRequest
{
    public IReadOnlyList<int>? RoleIds { get; init; }
    public IReadOnlyList<PermissionOverrideInput>? Overrides { get; init; }
    /// <summary>When true, DataScopeOverride is applied (null clears the override, the role scope then applies).</summary>
    public bool SetDataScope { get; init; }
    public string? DataScopeOverride { get; init; }
    public IReadOnlyList<ScopeAssignmentDto>? ScopeAssignments { get; init; }
    public string Reason { get; init; } = "";
    /// <summary>Optimistic concurrency: the AccessVersion the editor loaded; null skips the check.</summary>
    public int? ExpectedAccessVersion { get; init; }
}

public sealed record UpdateUserAccessResult
{
    public int EmployeeId { get; init; }
    public int AccessVersion { get; init; }
    public IReadOnlyList<string> EffectivePermissions { get; init; } = Array.Empty<string>();
}

/// <summary>GET access/audit row.</summary>
public sealed record AccessAuditEntryDto
{
    public long Id { get; init; }
    public DateTime AtUtc { get; init; }
    public int? ActorEmployeeId { get; init; }
    public string? ActorName { get; init; }
    public int? TargetEmployeeId { get; init; }
    public string? TargetName { get; init; }
    public string Action { get; init; } = "";
    public string? Details { get; init; }
    public string? Reason { get; init; }
    public string? IpAddress { get; init; }
    public string? UserAgent { get; init; }
}
