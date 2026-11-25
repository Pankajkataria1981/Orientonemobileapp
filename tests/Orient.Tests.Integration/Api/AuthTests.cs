using System.Net;
using Orient.Contracts;
using Orient.Contracts.Auth;
using Orient.Domain;

namespace Orient.Tests.Integration.Api;

[Collection(ApiCollection.Name)]
public sealed class AuthTests(ApiFixture f)
{
    [Fact]
    public async Task First_login_with_temporary_password_is_restricted_until_password_is_changed()
    {
        var code = f.NextCode("MC");
        await f.CreateEmployeeAsync(code, "Temp#Pass123", mustChange: true);
        var device = Guid.NewGuid();
        var (resp, login) = await f.LoginAsync(code, "Temp#Pass123", device);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(LoginResultCode.MustChangePassword, login!.Result);
        Assert.True(login.MustChangePassword);
        Assert.Equal(DeviceStatus.Approved, login.DeviceStatus); // first device auto-approved
        Assert.False(string.IsNullOrEmpty(login.RefreshToken));
        Assert.True(login.OfflineUntilUtc <= DateTime.UtcNow.AddMinutes(1)); // no offline unlock with a temporary password

        var http = f.Client(login.AccessToken);
        var blocked = await http.GetAsync("api/v1/attendance/mine");
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        Assert.Equal(ErrorCodes.MustChangePassword, await blocked.CodeAsync());
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("api/v1/auth/me")).StatusCode);

        var weak = await http.PostJson("api/v1/auth/change-password", new ChangePasswordRequest { CurrentPassword = "Temp#Pass123", NewPassword = "short" });
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        Assert.Equal(ErrorCodes.PasswordPolicy, await weak.CodeAsync());
        var containsCode = await http.PostJson("api/v1/auth/change-password", new ChangePasswordRequest { CurrentPassword = "Temp#Pass123", NewPassword = code + "#Xy9abc" });
        Assert.Equal(ErrorCodes.PasswordPolicy, await containsCode.CodeAsync());
        var reused = await http.PostJson("api/v1/auth/change-password", new ChangePasswordRequest { CurrentPassword = "Temp#Pass123", NewPassword = "Temp#Pass123" });
        Assert.Equal(ErrorCodes.PasswordPolicy, await reused.CodeAsync());

        var ok = await http.PostJson("api/v1/auth/change-password", new ChangePasswordRequest { CurrentPassword = "Temp#Pass123", NewPassword = "Strong#Field2026" });
        Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
        Assert.False(await f.ScalarAsync<bool>("SELECT MustChangePassword FROM dbo.AppUserCredential c JOIN dbo.AppEmployee e ON e.EmployeeID = c.EmployeeID WHERE e.EmployeeCode = @code", new { code }));

        // The current session continues: refreshing yields an unrestricted token.
        var refreshed = await f.Client().PostJson("api/v1/auth/refresh", new RefreshRequest { RefreshToken = login.RefreshToken!, DeviceId = device });
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var full = await refreshed.Read<LoginResponse>();
        Assert.Equal(LoginResultCode.Success, full.Result);
        Assert.False(full.MustChangePassword);
        Assert.Equal(HttpStatusCode.OK, (await f.Client(full.AccessToken).GetAsync("api/v1/attendance/mine")).StatusCode);

        // Old password no longer works, new one does.
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.LoginAsync(code, "Temp#Pass123", device)).Response.StatusCode);
        Assert.Equal(LoginResultCode.Success, (await f.LoginAsync(code, "Strong#Field2026", device)).Body!.Result);
    }

    [Fact]
    public async Task Repeated_wrong_passwords_lock_the_account_and_every_attempt_is_audited()
    {
        var code = f.NextCode("LK");
        var id = await f.CreateEmployeeAsync(code, "Right#Pass123");
        var device = Guid.NewGuid();
        HttpResponseMessage last = null!;
        for (var i = 0; i < 5; i++) last = (await f.LoginAsync(code, "Wrong#Pass" + i, device)).Response;
        Assert.True(await f.ScalarAsync<bool>("SELECT CASE WHEN LockoutEndUtc > SYSUTCDATETIME() THEN 1 ELSE 0 END FROM dbo.AppUserCredential WHERE EmployeeID = @id", new { id }));
        // Security review L-01: the lock is not revealed to the caller (no account enumeration).
        Assert.Equal(HttpStatusCode.Unauthorized, last.StatusCode);
        Assert.Equal(ErrorCodes.InvalidCredentials, await last.CodeAsync());

        var whileLocked = (await f.LoginAsync(code, "Right#Pass123", device)).Response;
        Assert.Equal(HttpStatusCode.Unauthorized, whileLocked.StatusCode);
        Assert.Equal(ErrorCodes.InvalidCredentials, await whileLocked.CodeAsync());
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppLoginAudit WHERE EmployeeID = @id AND Result = 2", new { id }));

        Assert.True(await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppLoginAudit WHERE EmployeeID = @id", new { id }) >= 6);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppSecurityEvent WHERE EmployeeID = @id AND EventType = 'ACCOUNT_LOCKED'", new { id }));

        // Unknown code: same 401 as a wrong password, audited without an employee id.
        var unknown = f.NextCode("NOPE");
        var resp = (await f.LoginAsync(unknown, "Whatever#123", Guid.NewGuid())).Response;
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        Assert.Equal(ErrorCodes.InvalidCredentials, await resp.CodeAsync());
        Assert.Equal(await Detail(whileLocked), await Detail(resp));
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppLoginAudit WHERE EmployeeCodeEntered = @unknown AND EmployeeID IS NULL AND Result = 1", new { unknown }));
    }

    private static async Task<string?> Detail(HttpResponseMessage r) =>
        System.Text.Json.JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.TryGetProperty("detail", out var d) ? d.GetString() : null;

    [Fact]
    public async Task Change_password_cannot_be_used_to_guess_while_the_account_is_locked()
    {
        var s = await f.NewSessionAsync();
        await f.ExecAsync("UPDATE dbo.AppUserCredential SET LockoutEndUtc = DATEADD(MINUTE, 30, SYSUTCDATETIME()) WHERE EmployeeID = @id", new { id = s.EmployeeId });
        var resp = await s.Http.PostJson("api/v1/auth/change-password", new ChangePasswordRequest { CurrentPassword = s.Password, NewPassword = "Another#Pass2026" });
        Assert.Equal((HttpStatusCode)423, resp.StatusCode);
        Assert.Equal(ErrorCodes.AccountLocked, await resp.CodeAsync());
        Assert.Equal(0, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppPasswordHistory WHERE EmployeeID = @id AND ChangeReason = 'Change'", new { id = s.EmployeeId }));
    }

    [Fact]
    public async Task Refresh_rotates_and_reuse_of_an_old_token_revokes_the_family()
    {
        var s = await f.NewSessionAsync();
        var anon = f.Client();
        var r1 = s.Login.RefreshToken!;
        var first = await anon.PostJson("api/v1/auth/refresh", new RefreshRequest { RefreshToken = r1, DeviceId = s.DeviceId });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var r2 = (await first.Read<LoginResponse>()).RefreshToken!;
        Assert.NotEqual(r1, r2);

        var reuse = await anon.PostJson("api/v1/auth/refresh", new RefreshRequest { RefreshToken = r1, DeviceId = s.DeviceId });
        Assert.Equal(HttpStatusCode.Unauthorized, reuse.StatusCode);
        Assert.Equal(ErrorCodes.TokenReuse, await reuse.CodeAsync());

        var afterFamilyRevoke = await anon.PostJson("api/v1/auth/refresh", new RefreshRequest { RefreshToken = r2, DeviceId = s.DeviceId });
        Assert.Equal(HttpStatusCode.Unauthorized, afterFamilyRevoke.StatusCode);
        Assert.Equal(0, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppRefreshToken WHERE EmployeeID = @id AND RevokedUtc IS NULL", new { id = s.EmployeeId }));
        Assert.True(await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppSecurityEvent WHERE EmployeeID = @id AND EventType = 'TOKEN_REUSE'", new { id = s.EmployeeId }) >= 1);

        var garbage = await anon.PostJson("api/v1/auth/refresh", new RefreshRequest { RefreshToken = "not-a-token", DeviceId = s.DeviceId });
        Assert.Equal(ErrorCodes.TokenInvalid, await garbage.CodeAsync());
    }

    [Fact]
    public async Task Revoked_device_is_rejected_with_401_DEVICE_REVOKED()
    {
        var s = await f.NewSessionAsync();
        Assert.Equal(HttpStatusCode.OK, (await s.Http.GetAsync("api/v1/attendance/mine")).StatusCode);

        await f.ExecAsync("UPDATE dbo.AppDeviceRegistration SET Status = 2, RevokedUtc = SYSUTCDATETIME() WHERE DeviceID = @d", new { d = s.DeviceId });
        f.InvalidateDevice(s.DeviceId); // the API re-reads within 60 s anyway

        var resp = await s.Http.GetAsync("api/v1/attendance/mine");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        Assert.Equal(ErrorCodes.DeviceRevoked, await resp.CodeAsync());

        var refresh = await f.Client().PostJson("api/v1/auth/refresh", new RefreshRequest { RefreshToken = s.Login.RefreshToken!, DeviceId = s.DeviceId });
        Assert.Equal(ErrorCodes.DeviceRevoked, await refresh.CodeAsync());

        var login = (await f.LoginAsync(s.Code, s.Password, s.DeviceId)).Response;
        Assert.Equal(HttpStatusCode.Forbidden, login.StatusCode);
        Assert.Equal(ErrorCodes.DeviceRevoked, await login.CodeAsync());
    }

    [Fact]
    public async Task Second_device_needs_approval_and_a_device_cannot_be_shared()
    {
        var s = await f.NewSessionAsync();
        var second = (await f.LoginAsync(s.Code, s.Password, Guid.NewGuid())).Response;
        Assert.Equal(HttpStatusCode.Forbidden, second.StatusCode);
        Assert.Equal(ErrorCodes.DeviceLimit, await second.CodeAsync());

        var other = f.NextCode("SH");
        await f.CreateEmployeeAsync(other, "Other#Pass123");
        var shared = (await f.LoginAsync(other, "Other#Pass123", s.DeviceId)).Response;
        Assert.Equal(HttpStatusCode.Forbidden, shared.StatusCode);
    }

    [Fact]
    public async Task Forgot_password_is_neutral_and_creates_a_request_for_the_administrator()
    {
        var code = f.NextCode("FP");
        await f.CreateEmployeeAsync(code, "Some#Pass123");
        var known = await f.Client().PostJson("api/v1/auth/forgot-password", new ForgotPasswordRequest { EmployeeCode = code, RegisteredMobile = "9876543210" });
        var unknown = await f.Client().PostJson("api/v1/auth/forgot-password", new ForgotPasswordRequest { EmployeeCode = f.NextCode("ZZ") });
        Assert.Equal(HttpStatusCode.Accepted, known.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, unknown.StatusCode);
        Assert.Equal(await known.Content.ReadAsStringAsync(), await unknown.Content.ReadAsStringAsync());
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppPasswordResetRequest WHERE EmployeeCodeEntered = @code AND EmployeeID IS NOT NULL AND Status = 1", new { code }));
    }

    [Fact]
    public async Task Logout_revokes_the_session()
    {
        var s = await f.NewSessionAsync();
        var resp = await s.Http.PostJson("api/v1/auth/logout", new LogoutRequest { RefreshToken = s.Login.RefreshToken, DeviceId = s.DeviceId });
        Assert.Equal(HttpStatusCode.NoContent, resp.StatusCode);
        var refresh = await f.Client().PostJson("api/v1/auth/refresh", new RefreshRequest { RefreshToken = s.Login.RefreshToken!, DeviceId = s.DeviceId });
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
    }

    [Fact]
    public async Task Unauthenticated_requests_get_problem_details()
    {
        var resp = await f.Client().GetAsync("api/v1/attendance/mine");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        Assert.Equal(ErrorCodes.TokenInvalid, await resp.CodeAsync());
        var health = await f.Client().GetAsync("health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }
}
