using Orient.Application.Common;
using Orient.Domain;

namespace Orient.Application.Security;

/// <summary>Password policy (PasswordMinLength setting + character classes + not the employee code). History is checked by the caller.</summary>
public static class PasswordPolicy
{
    public const int MaxLength = 128;
    public const int HistoryDepth = 5;

    public static IReadOnlyList<string> Check(string? password, int minLength, string employeeCode)
    {
        var problems = new List<string>();
        password ??= "";
        minLength = Math.Clamp(minLength, 8, MaxLength);
        if (password.Length < minLength) problems.Add($"Password must be at least {minLength} characters long.");
        if (password.Length > MaxLength) problems.Add($"Password must be at most {MaxLength} characters long.");
        if (!password.Any(char.IsUpper)) problems.Add("Password must contain an upper-case letter.");
        if (!password.Any(char.IsLower)) problems.Add("Password must contain a lower-case letter.");
        if (!password.Any(char.IsDigit)) problems.Add("Password must contain a digit.");
        if (!password.Any(c => !char.IsLetterOrDigit(c) && !char.IsWhiteSpace(c))) problems.Add("Password must contain a special character.");
        if (password.Any(char.IsControl)) problems.Add("Password must not contain control characters.");
        if (!string.IsNullOrWhiteSpace(employeeCode) && password.Contains(employeeCode.Trim(), StringComparison.OrdinalIgnoreCase))
            problems.Add("Password must not contain the employee code.");
        return problems;
    }
}

/// <summary>
/// Data-scope decisions for reads of another employee's records (claim scope_data):
/// all = organisation, dept = same department, team = direct reports, self = only own records.
/// The caller must ALSO hold the specific permission for the kind of data.
/// </summary>
public static class DataScopeRules
{
    public const string All = "all", Dept = "dept", Team = "team", Self = "self";

    private static int Rank(string? scope) => scope switch { All => 3, Dept => 2, Team => 1, _ => 0 };

    /// <summary>True for one of all | dept | team | self (exact, lower-case).</summary>
    public static bool IsValid(string? scope) => scope is All or Dept or Team or Self;

    /// <summary>Trims/lower-cases a scope; unknown or empty values become null.</summary>
    public static string? Normalize(string? scope)
    {
        var s = scope?.Trim().ToLowerInvariant();
        return IsValid(s) ? s : null;
    }

    /// <summary>
    /// Effective data scope (design §1.3): the per-user override (AppUserDataScope.DataScope) when set and valid, otherwise
    /// the broadest scope of the employee's ACTIVE roles; "self" when there is neither.
    /// </summary>
    public static string Effective(string? userOverride, IEnumerable<string?> activeRoleScopes) =>
        Normalize(userOverride) ?? Broadest(activeRoleScopes.Select(Normalize));

    /// <summary>Effective scope from role grants (inactive roles ignored).</summary>
    public static string Effective(string? userOverride, IEnumerable<RoleGrant> roles) =>
        Effective(userOverride, roles.Where(r => r.IsActive).Select(r => r.DataScope));

    /// <summary>Broadest scope among the employee's roles.</summary>
    public static string Broadest(IEnumerable<string?> scopes)
    {
        var best = Self;
        foreach (var s in scopes)
            if (Rank(s) > Rank(best)) best = s!;
        return best;
    }

    public static bool CanAccess(CallerContext caller, EmployeeScopeInfo subject, string requiredPermission)
    {
        if (subject.EmployeeId == caller.EmployeeId) return true;
        if (!caller.Has(requiredPermission)) return false;
        return caller.DataScope switch
        {
            All => true,
            Dept => caller.DepartmentId is not null && subject.DepartmentId == caller.DepartmentId,
            Team => subject.ManagerEmployeeId == caller.EmployeeId,
            _ => false
        };
    }
}

public sealed record DeviceRow(Guid DeviceId, int EmployeeId, DeviceStatus Status);

public sealed record DeviceRegistrationSettings(bool AutoApproveFirstDevice, bool SingleDeviceRestriction, int MaxDevicesPerEmployee);

public enum DeviceDecisionKind { UseExisting, RegisterApproved, RegisterPending, RegisterPendingLimitReached, BoundToOtherEmployee, Revoked, Pending }

/// <summary>
/// Device registration rules (ARCHITECTURE §7). A device row (DeviceID = app-generated GUID) is bound to exactly one employee.
/// First device ever + AutoApproveFirstDevice ⇒ approved. With SingleDeviceRestriction, at most MaxDevicesPerEmployee
/// approved devices; a further device is registered as PendingApproval (an administrator approves/revokes in the portal).
/// </summary>
public static class DevicePolicy
{
    public static DeviceDecisionKind Decide(Guid deviceId, int employeeId, DeviceRow? existing, IReadOnlyCollection<DeviceRow> employeeDevices, DeviceRegistrationSettings s)
    {
        if (existing is not null)
        {
            if (existing.EmployeeId != employeeId) return DeviceDecisionKind.BoundToOtherEmployee;
            return existing.Status switch
            {
                DeviceStatus.Approved => DeviceDecisionKind.UseExisting,
                DeviceStatus.PendingApproval => DeviceDecisionKind.Pending,
                _ => DeviceDecisionKind.Revoked
            };
        }

        var others = employeeDevices.Where(d => d.DeviceId != deviceId).ToList();
        var approved = others.Count(d => d.Status == DeviceStatus.Approved);
        var limitReached = s.SingleDeviceRestriction && approved >= Math.Max(1, s.MaxDevicesPerEmployee);
        if (limitReached) return DeviceDecisionKind.RegisterPendingLimitReached;
        if (!s.AutoApproveFirstDevice) return DeviceDecisionKind.RegisterPending;   // every device needs an administrator
        if (!s.SingleDeviceRestriction) return DeviceDecisionKind.RegisterApproved; // no restriction: any device of the employee
        // Restricted: only the very first device of an employee is approved automatically; replacements need approval.
        return others.Count == 0 ? DeviceDecisionKind.RegisterApproved : DeviceDecisionKind.RegisterPending;
    }
}
