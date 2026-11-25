using System.Data;
using Dapper;
using Microsoft.Extensions.Logging;
using Orient.Application.Abstractions;
using Orient.Application.Common;
using Orient.Application.Security;
using Orient.Application.Validation;
using Orient.Contracts;
using Orient.Contracts.Auth;
using Orient.Domain;
using Orient.Infrastructure.Data;
using Orient.Infrastructure.Security;

namespace Orient.Infrastructure.Services;

public sealed record RequestInfo(string? IpAddress, string? UserAgent, string? AppVersion, string? CorrelationId);

/// <summary>Mobile authentication (ARCHITECTURE §7): login, refresh rotation, logout, password change/forgot, device registration.</summary>
public sealed class AuthService(
    IDbConnectionFactory factory,
    IPasswordHasher hasher,
    ITokenService tokens,
    ISettingsProvider settings,
    DeviceService devices,
    IClock clock,
    ILogger<AuthService> logger,
    Audit.IAuditEventWriter auditEvents)
{
    private const string Channel = "mobile";

    /// <summary>Central audit (design §2): login success/failure/lockout, password change/reset, device decisions, logout. Never the password.</summary>
    private Task AuditAsync(string action, string result, int? employeeId, Guid? deviceId, RequestInfo info, AuditEventSeverity severity = AuditEventSeverity.Info,
        object? metadata = null, Guid? sessionId = null) =>
        auditEvents.TryWriteAsync(new Audit.AuditEventEntry
        {
            Module = Audit.AuditModules.Auth, Action = action, Category = AuditEventCategory.Security, Result = result, Severity = severity,
            EmployeeId = employeeId, DeviceId = deviceId, SessionId = sessionId, EntityType = employeeId is null ? null : "Employee",
            EntityId = employeeId?.ToString(System.Globalization.CultureInfo.InvariantCulture), IpAddress = info.IpAddress, ApplicationVersion = info.AppVersion,
            CorrelationId = info.CorrelationId, Metadata = metadata
        });
    // Hash of a random secret used to spend the same Argon2 time for unknown employee codes (no user enumeration by timing).
    private static readonly Lazy<string> DummyHash = new(() => new Core.Argon2PasswordHasher().Hash(Guid.NewGuid().ToString("N") + "Aa1!"));

    private sealed class CredentialRow
    {
        public int EmployeeID { get; set; }
        public string EmployeeCode { get; set; } = "";
        public string FullName { get; set; } = "";
        public int? DepartmentID { get; set; }
        public bool IsActive { get; set; }
        public string? PasswordHash { get; set; }
        public bool MustChangePassword { get; set; }
        public DateTime? PasswordExpiresUtc { get; set; }
        public DateTime? LockoutEndUtc { get; set; }
        public bool IsMobileUser { get; set; }
    }

    private static Task<CredentialRow?> LoadCredentialAsync(IDbConnection cn, string? code, int? employeeId, CancellationToken ct) =>
        cn.QuerySingleOrDefaultAsync<CredentialRow>(new CommandDefinition("""
            SELECT e.EmployeeID, e.EmployeeCode, e.FullName, e.DepartmentID, e.IsActive, c.PasswordHash, c.MustChangePassword, c.PasswordExpiresUtc,
                   c.LockoutEndUtc, ISNULL(c.IsMobileUser, 0) AS IsMobileUser
            FROM dbo.AppEmployee AS e LEFT JOIN dbo.AppUserCredential AS c ON c.EmployeeID = e.EmployeeID
            WHERE (@code IS NOT NULL AND e.EmployeeCode = @code) OR (@employeeId IS NOT NULL AND e.EmployeeID = @employeeId)
            """, new { code, employeeId }, cancellationToken: ct));

    private static Task LoginAuditAsync(IDbConnection cn, string code, LoginResultCode result, int? employeeId, Guid? deviceId, RequestInfo info, string? details, CancellationToken ct) =>
        cn.ExecuteAsync(new CommandDefinition("dbo.usp_AppLoginAudit_Insert", new
        {
            EmployeeCodeEntered = Db.Truncate(code, 30), Channel = Db.Ansi(Channel, 10), Result = (byte)result, EmployeeID = employeeId, DeviceID = deviceId,
            IpAddress = Db.Ansi(Db.Truncate(info.IpAddress, 45), 45), UserAgent = Db.Truncate(info.UserAgent, 400), AppVersion = Db.Truncate(info.AppVersion, 30),
            Details = Db.Truncate(details, 500)
        }, commandType: CommandType.StoredProcedure, cancellationToken: ct));

    private static OrientApiException LoginFailure(int status, string code, string message, LoginResultCode result, DateTime? lockoutEnd = null)
    {
        var ext = new Dictionary<string, object?> { ["loginResult"] = (int)result };
        if (lockoutEnd is not null) ext["lockoutEndUtc"] = Db.Utc(lockoutEnd.Value);
        return new OrientApiException(status, code, message, extensions: ext);
    }

    /// <summary>The single sign-in failure answer for unknown codes, wrong passwords and locked accounts (L-01).</summary>
    public const string InvalidCredentialsMessage = "Employee code or password is incorrect. After repeated failures the account is locked for a while.";

    private static OrientApiException InvalidCredentials() =>
        LoginFailure(401, ErrorCodes.InvalidCredentials, InvalidCredentialsMessage, LoginResultCode.InvalidCredentials);

    public async Task<LoginResponse> LoginAsync(LoginRequest req, RequestInfo info, CancellationToken ct)
    {
        RequestValidators.Validate(req);
        var code = req.EmployeeCode.Trim();
        var deviceId = req.Device.DeviceId;
        using var cn = await factory.OpenAsync(ct);
        var cred = await LoadCredentialAsync(cn, code, null, ct);
        var now = clock.UtcNow;

        if (cred?.PasswordHash is null)
        {
            hasher.Verify(req.Password, DummyHash.Value, out _); // constant-time behaviour for unknown codes
            await LoginAuditAsync(cn, code, LoginResultCode.InvalidCredentials, cred?.EmployeeID, null, info, cred is null ? "Unknown employee code" : "No credential", ct);
            await AuditAsync("LoginFailed", AuditEventResult.Failure, cred?.EmployeeID, null, info, AuditEventSeverity.Warning,
                new { reason = cred is null ? "UnknownCode" : "NoCredential" });
            throw InvalidCredentials();
        }

        if (cred.LockoutEndUtc is { } lockEnd && lockEnd > now)
        {
            hasher.Verify(req.Password, DummyHash.Value, out _);
            await LoginAuditAsync(cn, code, LoginResultCode.AccountLocked, cred.EmployeeID, deviceId, info, $"Attempt during lockout (until {lockEnd:u})", ct);
            await AuditAsync("LoginDuringLockout", AuditEventResult.Denied, cred.EmployeeID, deviceId, info, AuditEventSeverity.Warning);
            // Security review L-01: a locked account answers exactly like an unknown code or a wrong password (no account enumeration).
            throw InvalidCredentials();
        }

        if (!hasher.Verify(req.Password, cred.PasswordHash, out var needsRehash))
        {
            var failed = await cn.QuerySingleAsync<(int FailedCount, bool IsLockedOut, DateTime? LockoutEndUtc, int MaxFailedLogins, int? RemainingAttempts)>(
                new CommandDefinition("dbo.usp_AppEmployee_RecordFailedLogin", new
                {
                    EmployeeID = cred.EmployeeID, Channel = Db.Ansi(Channel, 10), DeviceID = (Guid?)deviceId, IpAddress = Db.Ansi(Db.Truncate(info.IpAddress, 45), 45),
                    UserAgent = Db.Truncate(info.UserAgent, 400), AppVersion = Db.Truncate(info.AppVersion, 30)
                }, commandType: CommandType.StoredProcedure, cancellationToken: ct));
            await AuditAsync("LoginFailed", AuditEventResult.Failure, cred.EmployeeID, deviceId, info, AuditEventSeverity.Warning, new { reason = "WrongPassword", failed.FailedCount });
            if (failed.IsLockedOut)
                await AuditAsync("AccountLocked", AuditEventResult.Denied, cred.EmployeeID, deviceId, info, AuditEventSeverity.High, new { lockoutEndUtc = failed.LockoutEndUtc });
            throw InvalidCredentials(); // the lock itself is recorded by the procedure (audit + ACCOUNT_LOCKED event)
        }

        // Deny unless explicitly permitted: the app-access permission (mobile.use) must be effective too, so a per-user
        // deny override or a role without app access blocks the mobile app even when IsMobileUser is set.
        var hasMobileUse = cred.IsActive && cred.IsMobileUser && await cn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM dbo.fn_AppEffectivePermissions(@id) WHERE PermissionCode = @code",
            new { id = cred.EmployeeID, code = Permissions.MobileUse }, cancellationToken: ct)) > 0;
        if (!cred.IsActive || !cred.IsMobileUser || !hasMobileUse)
        {
            await LoginAuditAsync(cn, code, LoginResultCode.AccountInactive, cred.EmployeeID, deviceId, info, !cred.IsActive ? "Inactive" : !cred.IsMobileUser ? "Not a mobile user" : "No mobile.use permission", ct);
            await AuditAsync("LoginFailed", AuditEventResult.Denied, cred.EmployeeID, deviceId, info, AuditEventSeverity.Warning,
                new { reason = !cred.IsActive ? "Inactive" : !cred.IsMobileUser ? "NotMobileUser" : "NoMobileUsePermission" });
            throw LoginFailure(403, ErrorCodes.AccountInactive, cred.IsActive ? "This account is not enabled for the mobile app." : "This account is inactive.", LoginResultCode.AccountInactive);
        }

        var (decision, deviceStatus) = await devices.RegisterAsync(cn, cred.EmployeeID, req.Device, info.IpAddress, ct);
        if (decision is not (DeviceDecisionKind.UseExisting or DeviceDecisionKind.RegisterApproved))
            await AuditAsync(decision switch
            {
                DeviceDecisionKind.BoundToOtherEmployee => "LoginDeviceOfOtherEmployee",
                DeviceDecisionKind.Revoked => "LoginDeviceRevoked",
                _ => "LoginDevicePendingApproval"
            }, AuditEventResult.Denied, cred.EmployeeID, decision == DeviceDecisionKind.BoundToOtherEmployee ? null : deviceId, info, AuditEventSeverity.Warning);
        switch (decision)
        {
            case DeviceDecisionKind.BoundToOtherEmployee:
                await LoginAuditAsync(cn, code, LoginResultCode.DeviceLimitReached, cred.EmployeeID, null, info, $"Device {deviceId} is registered to another employee", ct);
                await OpsWriter.SecurityEventAsync(cn, null, "DEVICE_SHARED", AlertSeverity.Warning, cred.EmployeeID, null, info.IpAddress, info.CorrelationId,
                    $"Login with device {deviceId} that belongs to another employee", ct);
                throw LoginFailure(403, ErrorCodes.Forbidden, "This phone is registered to another employee. Contact your administrator.", LoginResultCode.DeviceLimitReached);
            case DeviceDecisionKind.Revoked:
                await LoginAuditAsync(cn, code, LoginResultCode.DeviceRevoked, cred.EmployeeID, deviceId, info, null, ct);
                throw LoginFailure(403, ErrorCodes.DeviceRevoked, "This phone has been blocked or revoked by the administrator.", LoginResultCode.DeviceRevoked);
            case DeviceDecisionKind.RegisterPendingLimitReached:
                await LoginAuditAsync(cn, code, LoginResultCode.DeviceLimitReached, cred.EmployeeID, deviceId, info, null, ct);
                throw LoginFailure(403, ErrorCodes.DeviceLimit, "Device limit reached. This phone was registered and is waiting for administrator approval.", LoginResultCode.DeviceLimitReached);
            case DeviceDecisionKind.RegisterPending:
            case DeviceDecisionKind.Pending:
                await LoginAuditAsync(cn, code, LoginResultCode.DevicePendingApproval, cred.EmployeeID, deviceId, info, null, ct);
                throw LoginFailure(403, ErrorCodes.DevicePending, "This phone is waiting for administrator approval.", LoginResultCode.DevicePendingApproval);
        }

        var expired = cred.PasswordExpiresUtc is { } exp && exp <= now;
        var result = cred.MustChangePassword ? LoginResultCode.MustChangePassword : expired ? LoginResultCode.PasswordExpired : LoginResultCode.Success;
        await cn.ExecuteAsync(new CommandDefinition("dbo.usp_AppEmployee_RecordSuccessfulLogin", new
        {
            EmployeeID = cred.EmployeeID, Channel = Db.Ansi(Channel, 10), DeviceID = (Guid?)deviceId, IpAddress = Db.Ansi(Db.Truncate(info.IpAddress, 45), 45),
            UserAgent = Db.Truncate(info.UserAgent, 400), AppVersion = Db.Truncate(info.AppVersion ?? req.Device.AppVersion, 30), Result = (byte)result
        }, commandType: CommandType.StoredProcedure, cancellationToken: ct));

        if (needsRehash && result == LoginResultCode.Success)
            await cn.ExecuteAsync(new CommandDefinition("UPDATE dbo.AppUserCredential SET PasswordHash = @h, UpdatedUtc = SYSUTCDATETIME() WHERE EmployeeID = @id",
                new { h = Db.Ansi(hasher.Hash(req.Password), 256), id = cred.EmployeeID }, cancellationToken: ct));

        var response = await IssueAsync(cn, cred.EmployeeID, deviceId, null, null, result, deviceStatus, info, ct);
        await AuditAsync("LoginSucceeded", AuditEventResult.Success, cred.EmployeeID, deviceId, info, metadata: new { result = result.ToString() });
        await OpsWriter.TimelineAsync(cn, null, cred.EmployeeID, ActivityType.Login, now, clock.LocalDate(now), "Logged in on the mobile app", deviceId, ct: ct);
        return response;
    }

    /// <summary>Issues an access token (+ a new refresh token unless one was already rotated) and builds the LoginResponse.</summary>
    private async Task<LoginResponse> IssueAsync(IDbConnection cn, int employeeId, Guid deviceId, (string Token, DateTime Expires, Guid SessionId)? rotated,
        Guid? familyId, LoginResultCode result, DeviceStatus deviceStatus, RequestInfo info, CancellationToken ct)
    {
        var cred = await LoadCredentialAsync(cn, null, employeeId, ct) ?? throw new InvalidOperationException("Employee vanished.");
        var access = await EmployeeDirectory.GetAccessAsync(cn, employeeId, ct);
        var now = clock.UtcNow;
        var restricted = result is LoginResultCode.MustChangePassword or LoginResultCode.PasswordExpired;

        string refreshToken;
        DateTime refreshExpires;
        Guid sessionId;
        if (rotated is { } r) { refreshToken = r.Token; refreshExpires = r.Expires; sessionId = r.SessionId; }
        else
        {
            var days = await settings.GetIntAsync(SettingKeys.RefreshTokenDays, 30, employeeId, ct);
            var issued = tokens.CreateRefreshToken(TimeSpan.FromDays(Math.Clamp(days, 1, 365)));
            var row = await cn.QuerySingleAsync<(long RefreshTokenID, Guid FamilyID, Guid SessionID, DateTime ExpiresUtc)>(new CommandDefinition("dbo.usp_AppRefreshToken_Issue", new
            {
                EmployeeID = employeeId, TokenHash = Db.Ansi(Convert.ToHexString(issued.Hash).ToLowerInvariant(), 64, true), ExpiresUtc = issued.ExpiresUtc,
                DeviceID = (Guid?)deviceId, FamilyID = familyId, SessionID = (Guid?)null, Client = Db.Ansi("mobile", 10), IpAddress = Db.Ansi(Db.Truncate(info.IpAddress, 45), 45)
            }, commandType: CommandType.StoredProcedure, cancellationToken: ct));
            refreshToken = issued.Token; refreshExpires = issued.ExpiresUtc; sessionId = row.SessionID;
        }

        var minutes = await settings.GetIntAsync(SettingKeys.AccessTokenMinutes, 30, employeeId, ct);
        var (accessToken, accessExpires) = tokens.CreateAccessToken(new TokenSubject(employeeId, cred.EmployeeCode, cred.FullName, deviceId, sessionId,
            cred.DepartmentID, access.DataScope, access.Roles, restricted ? Array.Empty<string>() : access.Permissions) { PasswordChangeRequired = restricted },
            TimeSpan.FromMinutes(Math.Clamp(minutes, 5, 240)));

        var offlineHours = await settings.GetIntAsync(SettingKeys.OfflineLoginExpiryHours, 72, employeeId, ct);
        return new LoginResponse
        {
            Result = result,
            AccessToken = accessToken,
            AccessTokenExpiresUtc = accessExpires,
            RefreshToken = refreshToken,
            RefreshTokenExpiresUtc = Db.Utc(refreshExpires),
            MustChangePassword = restricted,
            DeviceStatus = deviceStatus,
            Employee = await EmployeeDirectory.GetProfileAsync(cn, employeeId, access, ct),
            // A temporary/expired password never grants offline unlock.
            OfflineUntilUtc = restricted ? now : now.AddHours(Math.Clamp(offlineHours, 1, 720)),
            SettingsVersion = await settings.GetVersionAsync(ct),
            ServerTimeUtc = now,
            Message = result switch
            {
                LoginResultCode.MustChangePassword => "You must change your password before continuing.",
                LoginResultCode.PasswordExpired => "Your password has expired. Please change it.",
                _ => null
            }
        };
    }

    private sealed class RotateRow
    {
        public byte Status { get; set; }
        public string StatusName { get; set; } = "";
        public int? EmployeeID { get; set; }
        public Guid? DeviceID { get; set; }
        public Guid? FamilyID { get; set; }
        public Guid? SessionID { get; set; }
        public long? NewRefreshTokenID { get; set; }
        public DateTime? NewExpiresUtc { get; set; }
    }

    public async Task<LoginResponse> RefreshAsync(RefreshRequest req, RequestInfo info, CancellationToken ct)
    {
        RequestValidators.Validate(req);
        using var cn = await factory.OpenAsync(ct);
        var oldHash = TokenService.HashRefreshTokenHex(req.RefreshToken.Trim());
        var next = tokens.CreateRefreshToken(TimeSpan.FromDays(30)); // lifetime fixed below from the employee's settings
        var rot = await cn.QuerySingleAsync<RotateRow>(new CommandDefinition("dbo.usp_AppRefreshToken_Rotate", new
        {
            OldHash = Db.Ansi(oldHash, 64, true), NewHash = Db.Ansi(Convert.ToHexString(next.Hash).ToLowerInvariant(), 64, true),
            NewExpiresUtc = clock.UtcNow.AddDays(await RefreshDaysForTokenAsync(cn, oldHash, ct)),
            DeviceID = req.DeviceId == Guid.Empty ? (Guid?)null : req.DeviceId, IpAddress = Db.Ansi(Db.Truncate(info.IpAddress, 45), 45)
        }, commandType: CommandType.StoredProcedure, cancellationToken: ct));

        switch (rot.Status)
        {
            case 0: break;
            case 3:
                logger.LogWarning("Refresh token reuse detected for employee {EmployeeId}; family {FamilyId} revoked", rot.EmployeeID, rot.FamilyID);
                await AuditAsync("RefreshTokenReuseDetected", AuditEventResult.Denied, rot.EmployeeID, rot.DeviceID, info, AuditEventSeverity.High);
                throw new OrientApiException(401, ErrorCodes.TokenReuse, "This sign-in was revoked because an old refresh token was reused. Please sign in again.");
            case 5: throw new OrientApiException(401, ErrorCodes.AccountInactive, "This account is inactive.");
            case 6:
                if (rot.DeviceID is { } dev) devices.Invalidate(dev);
                throw new OrientApiException(401, ErrorCodes.DeviceRevoked, "This phone has been blocked or revoked by the administrator.");
            default: throw new OrientApiException(401, ErrorCodes.TokenInvalid, $"The refresh token is not valid ({rot.StatusName}). Please sign in again.");
        }

        var employeeId = rot.EmployeeID!.Value;
        var deviceId = rot.DeviceID ?? req.DeviceId;
        var cred = await LoadCredentialAsync(cn, null, employeeId, ct);
        var now = clock.UtcNow;
        var result = cred!.MustChangePassword ? LoginResultCode.MustChangePassword
            : cred.PasswordExpiresUtc is { } exp && exp <= now ? LoginResultCode.PasswordExpired : LoginResultCode.Success;
        var status = (await devices.GetStatusAsync(deviceId, ct)).Status;
        return await IssueAsync(cn, employeeId, deviceId, (next.Token, rot.NewExpiresUtc!.Value, rot.SessionID!.Value), rot.FamilyID, result, status, info, ct);
    }

    private async Task<int> RefreshDaysForTokenAsync(IDbConnection cn, string hash, CancellationToken ct)
    {
        var emp = await cn.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT EmployeeID FROM dbo.AppRefreshToken WHERE TokenHash = @h",
            new { h = Db.Ansi(hash, 64, true) }, cancellationToken: ct));
        return Math.Clamp(await settings.GetIntAsync(SettingKeys.RefreshTokenDays, 30, emp, ct), 1, 365);
    }

    public async Task LogoutAsync(LogoutRequest? req, CallerContext? caller, RequestInfo info, CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        if (!string.IsNullOrWhiteSpace(req?.RefreshToken))
            await cn.ExecuteAsync(new CommandDefinition("dbo.usp_AppRefreshToken_Revoke", new
            {
                TokenHash = Db.Ansi(TokenService.HashRefreshTokenHex(req.RefreshToken.Trim()), 64, true), Reason = Db.Ansi("Logout", 30), RevokeFamily = true
            }, commandType: CommandType.StoredProcedure, cancellationToken: ct));
        if (caller is not null)
        {
            await cn.ExecuteAsync(new CommandDefinition(
                "UPDATE dbo.AppRefreshToken SET RevokedUtc = SYSUTCDATETIME(), RevokedReason = 'Logout' WHERE EmployeeID = @emp AND SessionID = @sid AND RevokedUtc IS NULL",
                new { emp = caller.EmployeeId, sid = caller.SessionId }, cancellationToken: ct));
            var now = clock.UtcNow;
            await OpsWriter.TimelineAsync(cn, null, caller.EmployeeId, ActivityType.Logout, now, clock.LocalDate(now), "Logged out", caller.DeviceId, ct: ct);
            await AuditAsync("Logout", AuditEventResult.Success, caller.EmployeeId, caller.DeviceId, info, sessionId: caller.SessionId);
        }
    }

    public async Task ChangePasswordAsync(CallerContext caller, ChangePasswordRequest? req, CancellationToken ct)
    {
        var v = new ValidationBuilder();
        if (req is null || string.IsNullOrEmpty(req.CurrentPassword)) v.Add("currentPassword", "Is required.");
        if (req is null || string.IsNullOrEmpty(req.NewPassword)) v.Add("newPassword", "Is required.");
        v.ThrowIfAny();
        if (req!.CurrentPassword.Length > 256) throw OrientApiException.Validation("currentPassword", "Too long.");

        using var cn = await factory.OpenAsync(ct);
        var cred = await LoadCredentialAsync(cn, null, caller.EmployeeId, ct);
        if (cred?.PasswordHash is null || !cred.IsActive) throw new OrientApiException(403, ErrorCodes.AccountInactive, "This account is inactive.");
        // Security review L-02: no password guessing through change-password while the account is locked.
        if (cred.LockoutEndUtc is { } lockEnd && lockEnd > clock.UtcNow)
            throw LoginFailure(423, ErrorCodes.AccountLocked, "The account is temporarily locked after too many failed attempts.", LoginResultCode.AccountLocked, lockEnd);
        if (!hasher.Verify(req.CurrentPassword, cred.PasswordHash, out _))
        {
            var failed = await cn.QuerySingleAsync<(int FailedCount, bool IsLockedOut, DateTime? LockoutEndUtc, int MaxFailedLogins, int? RemainingAttempts)>(
                new CommandDefinition("dbo.usp_AppEmployee_RecordFailedLogin", new
                {
                    EmployeeID = caller.EmployeeId, Channel = Db.Ansi(Channel, 10), DeviceID = (Guid?)caller.DeviceId, IpAddress = Db.Ansi(Db.Truncate(caller.IpAddress, 45), 45),
                    UserAgent = Db.Truncate(caller.UserAgent, 400), AppVersion = Db.Truncate(caller.AppVersion, 30)
                }, commandType: CommandType.StoredProcedure, cancellationToken: ct));
            var reqInfo = new RequestInfo(caller.IpAddress, caller.UserAgent, caller.AppVersion, caller.CorrelationId);
            await AuditAsync("PasswordChangeFailed", AuditEventResult.Failure, caller.EmployeeId, caller.DeviceId, reqInfo, AuditEventSeverity.Warning);
            if (failed.IsLockedOut)
            {
                await AuditAsync("AccountLocked", AuditEventResult.Denied, caller.EmployeeId, caller.DeviceId, reqInfo, AuditEventSeverity.High);
                throw LoginFailure(423, ErrorCodes.AccountLocked, "The account is temporarily locked after too many failed attempts.", LoginResultCode.AccountLocked, failed.LockoutEndUtc);
            }
            throw new OrientApiException(400, ErrorCodes.InvalidCredentials, "The current password is incorrect.");
        }

        var min = await settings.GetIntAsync(SettingKeys.PasswordMinLength, 8, caller.EmployeeId, ct);
        var problems = PasswordPolicy.Check(req.NewPassword, min, cred.EmployeeCode).ToList();
        if (req.NewPassword == req.CurrentPassword) problems.Add("The new password must be different from the current password.");
        if (problems.Count == 0)
        {
            var history = await cn.QueryAsync<string>(new CommandDefinition(
                $"SELECT TOP ({PasswordPolicy.HistoryDepth}) PasswordHash FROM dbo.AppPasswordHistory WHERE EmployeeID = @id ORDER BY CreatedUtc DESC, PasswordHistoryID DESC",
                new { id = caller.EmployeeId }, cancellationToken: ct));
            if (history.Any(h => hasher.Verify(req.NewPassword, h, out _)))
                problems.Add($"The new password must not be one of your last {PasswordPolicy.HistoryDepth} passwords.");
        }
        if (problems.Count > 0)
            throw new OrientApiException(400, ErrorCodes.PasswordPolicy, "The new password does not meet the password policy.",
                new Dictionary<string, string[]> { ["newPassword"] = problems.ToArray() });

        var hash = hasher.Hash(req.NewPassword);
        var expiryDays = await settings.GetIntAsync(SettingKeys.PasswordExpiryDays, 0, caller.EmployeeId, ct);
        using (var tx = cn.BeginTransaction())
        {
            await cn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.AppUserCredential
                   SET PasswordHash = @hash, MustChangePassword = 0, PasswordChangedUtc = SYSUTCDATETIME(),
                       PasswordExpiresUtc = CASE WHEN @days > 0 THEN DATEADD(DAY, @days, SYSUTCDATETIME()) END,
                       SecurityStamp = NEWID(), FailedCount = 0, LockoutEndUtc = NULL, UpdatedUtc = SYSUTCDATETIME()
                 WHERE EmployeeID = @id;
                INSERT dbo.AppPasswordHistory (EmployeeID, PasswordHash, ChangeReason, ChangedByEmployeeID) VALUES (@id, @hash, 'Change', @id);
                -- every other session of this employee is signed out; the current session continues (it refreshes to drop the restriction)
                UPDATE dbo.AppRefreshToken SET RevokedUtc = SYSUTCDATETIME(), RevokedReason = 'PasswordChanged'
                 WHERE EmployeeID = @id AND RevokedUtc IS NULL AND SessionID <> @sid;
                """, new { hash = Db.Ansi(hash, 256), days = expiryDays, id = caller.EmployeeId, sid = caller.SessionId }, tx, cancellationToken: ct));
            await Core.SqlAuditWriter.WriteAsync(new AuditEntry("PasswordChanged", "AppUserCredential", caller.EmployeeId.ToString(), caller.EmployeeId,
                IpAddress: caller.IpAddress, CorrelationId: caller.CorrelationId), cn, tx, ct);
            tx.Commit();
        }
        await AuditAsync("PasswordChanged", AuditEventResult.Success, caller.EmployeeId, caller.DeviceId,
            new RequestInfo(caller.IpAddress, caller.UserAgent, caller.AppVersion, caller.CorrelationId), AuditEventSeverity.Warning);
    }

    public async Task ForgotPasswordAsync(ForgotPasswordRequest req, RequestInfo info, CancellationToken ct)
    {
        RequestValidators.Validate(req);
        var code = req.EmployeeCode.Trim();
        using var cn = await factory.OpenAsync(ct);
        var emp = await cn.QuerySingleOrDefaultAsync<ForgotRow>(new CommandDefinition(
            "SELECT EmployeeID, IsActive, Mobile FROM dbo.AppEmployee WHERE EmployeeCode = @code", new { code }, cancellationToken: ct));
        int? employeeId = emp?.EmployeeID;
        var entered = Digits(req.RegisteredMobile);
        var mobileMatches = emp?.Mobile is null || entered.Length == 0
            ? (bool?)null
            : Digits(emp.Mobile).EndsWith(entered[^Math.Min(10, entered.Length)..], StringComparison.Ordinal);

        // At most one pending request per employee/day; the response is identical in every case (no account enumeration).
        var recent = await cn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM dbo.AppPasswordResetRequest
            WHERE EmployeeCodeEntered = @code AND Status = 1 AND RequestedUtc > DATEADD(HOUR, -24, SYSUTCDATETIME())
            """, new { code }, cancellationToken: ct));
        if (recent == 0)
        {
            await cn.ExecuteAsync(new CommandDefinition("""
                INSERT dbo.AppPasswordResetRequest (EmployeeID, EmployeeCodeEntered, RegisteredMobile, DeviceID, IpAddress, Remarks)
                VALUES (@employeeId, @code, @mobile, @deviceId, @ip, @remarks)
                """, new
            {
                employeeId, code = Db.Truncate(code, 30), mobile = Db.Truncate(req.RegisteredMobile, 20), deviceId = req.DeviceId == Guid.Empty ? null : req.DeviceId,
                ip = Db.Ansi(Db.Truncate(info.IpAddress, 45), 45),
                remarks = employeeId is null ? "Unknown employee code" : mobileMatches == false ? "Registered mobile does not match" : emp!.IsActive ? null : "Employee inactive"
            }, cancellationToken: ct));
            await OpsWriter.SecurityEventAsync(cn, null, "PASSWORD_RESET_REQUESTED", employeeId is null || mobileMatches == false ? AlertSeverity.Warning : AlertSeverity.Info,
                employeeId, req.DeviceId == Guid.Empty ? null : req.DeviceId, info.IpAddress, info.CorrelationId,
                $"Forgot-password request for code '{Db.Truncate(code, 30)}'" + (mobileMatches == false ? " (mobile mismatch)" : ""), ct);
            await AuditAsync("PasswordResetRequested", AuditEventResult.Success, employeeId, req.DeviceId == Guid.Empty ? null : req.DeviceId, info,
                employeeId is null || mobileMatches == false ? AuditEventSeverity.Warning : AuditEventSeverity.Info);
        }
    }

    private sealed class ForgotRow
    {
        public int EmployeeID { get; set; }
        public bool IsActive { get; set; }
        public string? Mobile { get; set; }
    }

    private static string Digits(string? s) => new((s ?? "").Where(char.IsDigit).ToArray());

    public async Task<RegisterDeviceResponse> RegisterDeviceAsync(CallerContext caller, RegisterDeviceRequest? req, CancellationToken ct)
    {
        var v = new ValidationBuilder();
        RequestValidators.Device(v, req?.Device, "device");
        v.ThrowIfAny();
        using var cn = await factory.OpenAsync(ct);
        var (decision, status) = await devices.RegisterAsync(cn, caller.EmployeeId, req!.Device, caller.IpAddress, ct);
        return decision switch
        {
            DeviceDecisionKind.BoundToOtherEmployee => throw OrientApiException.Forbidden("This phone is registered to another employee."),
            DeviceDecisionKind.RegisterPendingLimitReached => new RegisterDeviceResponse { Status = status, Message = "Device limit reached; waiting for administrator approval." },
            DeviceDecisionKind.Pending or DeviceDecisionKind.RegisterPending => new RegisterDeviceResponse { Status = status, Message = "Waiting for administrator approval." },
            DeviceDecisionKind.Revoked => new RegisterDeviceResponse { Status = status, Message = "This phone has been blocked or revoked." },
            _ => new RegisterDeviceResponse { Status = status, Message = "Device registered." }
        };
    }

    public async Task<EmployeeProfileDto> MeAsync(CallerContext caller, CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        var access = await EmployeeDirectory.GetAccessAsync(cn, caller.EmployeeId, ct);
        return await EmployeeDirectory.GetProfileAsync(cn, caller.EmployeeId, access, ct) ?? throw OrientApiException.NotFound("Employee not found.");
    }
}
