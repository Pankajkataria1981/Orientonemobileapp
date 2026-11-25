using System.Security.Cryptography;
using System.Text;
using Orient.Domain;

namespace Orient.Application.Security;

/// <summary>Permissions granted by one of the employee's roles.</summary>
/// <param name="IsActive">Role AND the employee's assignment to it are active.</param>
/// <param name="DataScope">Role data scope: all | dept | team | self.</param>
public sealed record RoleGrant(string RoleName, bool IsActive, IReadOnlyCollection<string> Permissions, string? DataScope = null);

/// <summary>AppUserPermissionOverride row. Effect "G" grant / "D" deny (Orient.Domain.PermissionEffects).</summary>
public sealed record PermissionOverride(string Code, string Effect, DateTime? ExpiresUtc = null)
{
    public bool IsEffective(DateTime nowUtc) => ExpiresUtc is null || ExpiresUtc.Value > nowUtc;
}

/// <summary>State of one permission for the portal matrix.</summary>
public sealed record PermissionState(string Code, bool Inherited, string? ActiveOverride, bool Effective);

/// <summary>
/// Effective permission precedence (design §1.2):
/// (grants of ACTIVE roles ∪ unexpired 'G' overrides) − unexpired 'D' overrides. An explicit deny always wins
/// (also over SuperAdmin role grants). Nothing is granted by default.
/// </summary>
public static class EffectivePermissions
{
    public static IReadOnlySet<string> Compute(IEnumerable<RoleGrant>? roles, IEnumerable<PermissionOverride>? overrides, DateTime nowUtc)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in roles ?? Enumerable.Empty<RoleGrant>())
            if (r.IsActive)
                foreach (var p in r.Permissions)
                    if (!string.IsNullOrWhiteSpace(p)) result.Add(p.Trim());

        var active = (overrides ?? Enumerable.Empty<PermissionOverride>()).Where(o => o.IsEffective(nowUtc)).ToList();
        foreach (var o in active.Where(o => o.Effect == PermissionEffects.Grant)) result.Add(o.Code.Trim());
        foreach (var o in active.Where(o => o.Effect == PermissionEffects.Deny)) result.Remove(o.Code.Trim());
        return result;
    }

    /// <summary>True when <paramref name="code"/> is effective (same precedence as <see cref="Compute"/>).</summary>
    public static bool Has(string code, IEnumerable<RoleGrant>? roles, IEnumerable<PermissionOverride>? overrides, DateTime nowUtc) =>
        Compute(roles, overrides, nowUtc).Contains(code);

    /// <summary>Per-code state (inherited / active override / effective) for the given codes (e.g. PermissionRegistry).</summary>
    public static IReadOnlyList<PermissionState> Explain(IEnumerable<string> codes, IEnumerable<RoleGrant>? roles,
        IEnumerable<PermissionOverride>? overrides, DateTime nowUtc)
    {
        var roleList = (roles ?? Enumerable.Empty<RoleGrant>()).ToList();
        var overrideList = (overrides ?? Enumerable.Empty<PermissionOverride>()).ToList();
        var inherited = roleList.Where(r => r.IsActive).SelectMany(r => r.Permissions).ToHashSet(StringComparer.Ordinal);
        var effective = Compute(roleList, overrideList, nowUtc);
        return codes.Select(c =>
        {
            var active = overrideList.Where(o => o.Code == c && o.IsEffective(nowUtc)).Select(o => o.Effect).ToList();
            var ov = active.Contains(PermissionEffects.Deny) ? PermissionEffects.Deny
                   : active.Contains(PermissionEffects.Grant) ? PermissionEffects.Grant : null;
            return new PermissionState(c, inherited.Contains(c), ov, effective.Contains(c));
        }).ToList();
    }

    /// <summary>
    /// H-01 subset rule: codes the grantor may NOT grant (it does not hold them itself). SuperAdmin is exempt.
    /// Returns an empty list when everything is grantable.
    /// </summary>
    public static IReadOnlyList<string> NotGrantable(IEnumerable<string> requestedGrants, IReadOnlySet<string> grantorEffective, bool grantorIsSuperAdmin) =>
        grantorIsSuperAdmin
            ? Array.Empty<string>()
            : requestedGrants.Where(c => !grantorEffective.Contains(c)).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>Lower-case hex SHA-256 of the sorted, newline-joined codes (AppDevicePermissionSnapshot.PermissionsHash).</summary>
    public static string Hash(IEnumerable<string> permissions)
    {
        var joined = string.Join("\n", permissions.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(joined))).ToLowerInvariant();
    }
}
