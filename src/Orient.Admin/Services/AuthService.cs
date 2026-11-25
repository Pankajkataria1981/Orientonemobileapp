using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Orient.Admin.Data;
using Orient.Admin.Security;
using Orient.Application.Abstractions;
using Orient.Domain;

namespace Orient.Admin.Services;

public sealed record LoginOutcome(bool Success, string? Error, ClaimsPrincipal? Principal = null, bool MustChangePassword = false);

/// <summary>
/// Portal sign-in against AppUserCredential (IsPortalUser = 1) with Argon2id, lockout procedures and login audit
/// (channel 'portal'). Builds the cookie principal (roles, permissions, data scope, security stamp).
/// </summary>
public sealed class AuthService(
    AccountRepository repo,
    IPasswordHasher hasher,
    ISettingsProvider settings,
    PortalAudit audit,
    Db db,
    ILogger<AuthService> logger)
{
    // Used to equalise timing when the employee code is unknown (no user enumeration through response time).
    private static readonly Lazy<string> DummyHash = new(() => new Orient.Infrastructure.Core.Argon2PasswordHasher().Hash("dummy-" + Guid.NewGuid()));

    public async Task<LoginOutcome> LoginAsync(string code, string password, string? ip, string? ua, CancellationToken ct)
    {
        code = (code ?? "").Trim();
        // Security review L-01: unknown code, wrong password and locked account all get this same answer.
        const string generic = "Invalid employee code or password. After repeated failures the account is locked for a while.";
        if (code.Length == 0 || string.IsNullOrEmpty(password)) return new(false, generic);

        var row = await repo.GetByCodeAsync(code, ct);
        if (row is null || row.PasswordHash is null)
        {
            hasher.Verify(password, DummyHash.Value, out _);
            await repo.InsertLoginAuditAsync(code, (byte)LoginResultCode.InvalidCredentials, row?.EmployeeID, ip, ua,
                row is null ? "Unknown employee code" : "No credential", ct);
            return new(false, generic);
        }

        if (row.LockoutEndUtc is { } lockEnd && lockEnd > DateTime.UtcNow)
        {
            hasher.Verify(password, DummyHash.Value, out _); // same timing as a real check
            await repo.InsertLoginAuditAsync(code, (byte)LoginResultCode.AccountLocked, row.EmployeeID, ip, ua, $"Attempt while locked (until {lockEnd:u})", ct);
            return new(false, generic);
        }

        if (!hasher.Verify(password, row.PasswordHash, out var needsRehash))
        {
            await repo.RecordFailedAsync(row.EmployeeID, ip, ua, ct); // counts, locks and audits; the answer stays generic
            return new(false, generic);
        }

        if (!row.IsActive)
        {
            await repo.InsertLoginAuditAsync(code, (byte)LoginResultCode.AccountInactive, row.EmployeeID, ip, ua, "Inactive employee", ct);
            return new(false, "This account is deactivated. Contact the administrator.");
        }
        if (row.IsPortalUser != true)
        {
            await repo.InsertLoginAuditAsync(code, (byte)LoginResultCode.InvalidCredentials, row.EmployeeID, ip, ua, "Not a portal user", ct);
            return new(false, "This account is not enabled for the administrator portal.");
        }

        if (needsRehash)
        {
            try { await repo.RehashAsync(row.EmployeeID, hasher.Hash(password), ct); }
            catch (Exception ex) { logger.LogWarning(ex, "Password rehash failed for employee {Id}", row.EmployeeID); }
        }

        var expired = row.PasswordExpiresUtc is { } exp && exp <= DateTime.UtcNow;
        var mustChange = row.MustChangePassword == true || expired;
        var result = row.MustChangePassword == true ? LoginResultCode.MustChangePassword
                   : expired ? LoginResultCode.PasswordExpired : LoginResultCode.Success;
        await repo.RecordSuccessAsync(row.EmployeeID, (byte)result, ip, ua, ct);

        var principal = await BuildPrincipalAsync(row, mustChange, ct);
        await audit.WriteAsync("PortalLogin", "AppEmployee", row.EmployeeID, null,
            new { row.EmployeeCode, Result = result.ToString(), Ip = ip }, ct, actorOverride: row.EmployeeID);
        return new(true, null, principal, mustChange);
    }

    public async Task<ClaimsPrincipal> BuildPrincipalAsync(LoginRow row, bool mustChange, CancellationToken ct)
    {
        var access = await repo.GetAccessAsync(row.EmployeeID, ct);
        var scope = access.Roles.Select(r => r.Scope).OrderByDescending(DataScope.Rank).FirstOrDefault() ?? "self";
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, row.EmployeeID.ToString()),
            new(ClaimTypes.Name, row.EmployeeCode),
            new(PortalClaims.FullName, row.FullName),
            new(OrientClaims.EmployeeId, row.EmployeeID.ToString()),
            new(OrientClaims.EmployeeCode, row.EmployeeCode),
            new(OrientClaims.DataScope, scope),
            new(PortalClaims.SecurityStamp, row.SecurityStamp?.ToString() ?? "")
        };
        if (row.DepartmentID is not null) claims.Add(new(OrientClaims.DepartmentId, row.DepartmentID.Value.ToString()));
        if (mustChange) claims.Add(new(PortalClaims.MustChangePassword, "1"));
        claims.AddRange(access.Roles.Select(r => new Claim(ClaimTypes.Role, r.Role)));
        claims.AddRange(access.Permissions.Select(p => new Claim(OrientClaims.Permission, p)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme, ClaimTypes.Name, ClaimTypes.Role));
    }

    public async Task<(bool Ok, IReadOnlyList<string> Errors)> ChangePasswordAsync(int employeeId, string current, string newPassword, CancellationToken ct, string? ip = null, string? ua = null)
    {
        var row = await repo.GetByIdAsync(employeeId, ct);
        if (row?.PasswordHash is null) return (false, new[] { "Account not found." });
        // Security review L-02: wrong current passwords count towards the shared lockout, and a locked account cannot be guessed here.
        if (row.LockoutEndUtc is { } lockEnd && lockEnd > DateTime.UtcNow)
            return (false, new[] { $"The account is locked until {lockEnd:yyyy-MM-dd HH:mm} UTC because of repeated wrong passwords. Try again later." });
        if (!hasher.Verify(current, row.PasswordHash, out _))
        {
            var failed = await repo.RecordFailedAsync(employeeId, ip, ua, ct);
            return (false, new[] { failed.IsLockedOut
                ? "The current password is not correct. The account is now locked because of repeated wrong passwords."
                : "The current password is not correct." });
        }

        var minLength = await settings.GetIntAsync(SettingKeys.PasswordMinLength, 8, employeeId, ct);
        var errors = PasswordPolicy.Validate(newPassword, minLength, row.EmployeeCode).ToList();
        if (errors.Count == 0 && await IsReusedAsync(employeeId, newPassword, ct))
            errors.Add($"The new password must differ from your last {PasswordPolicy.HistoryDepth} passwords.");
        if (errors.Count > 0) return (false, errors);

        var expiryDays = await settings.GetIntAsync(SettingKeys.PasswordExpiryDays, 0, employeeId, ct);
        var hash = hasher.Hash(newPassword);
        await db.InTransactionAsync(async (cn, tx) =>
        {
            await AccountRepository.SetPasswordAsync(cn, tx, employeeId, hash, false, expiryDays, "Change", employeeId, ct);
            await audit.WriteAsync(cn, tx, "PasswordChanged", "AppUserCredential", employeeId, null,
                new { Channel = "portal", PasswordExpiryDays = expiryDays }, ct);
        }, ct);
        return (true, Array.Empty<string>());
    }

    public async Task<bool> IsReusedAsync(int employeeId, string password, CancellationToken ct)
    {
        foreach (var old in await repo.GetRecentHashesAsync(employeeId, PasswordPolicy.HistoryDepth, ct))
            if (hasher.Verify(password, old, out _)) return true;
        return false;
    }

    /// <summary>Cookie re-validation: security stamp unchanged, still active and portal-enabled; claims refreshed.</summary>
    public async Task<ClaimsPrincipal?> RevalidateAsync(ClaimsPrincipal current, CancellationToken ct)
    {
        var id = ClaimReader.EmployeeId(current);
        if (id == 0) return null;
        var row = await repo.GetByIdAsync(id, ct);
        if (row is null || !row.IsActive || row.IsPortalUser != true) return null;
        if (!string.Equals(row.SecurityStamp?.ToString(), current.FindFirstValue(PortalClaims.SecurityStamp), StringComparison.OrdinalIgnoreCase))
            return null;
        var mustChange = current.HasClaim(PortalClaims.MustChangePassword, "1");
        return await BuildPrincipalAsync(row, mustChange, ct);
    }

    public Task LogoutAuditAsync(int employeeId, string code, CancellationToken ct) =>
        audit.WriteAsync("PortalLogout", "AppEmployee", employeeId, null, new { EmployeeCode = code }, ct, actorOverride: employeeId);

    public static AuthenticationProperties CookieProperties() => new() { IsPersistent = false, AllowRefresh = true };
}
