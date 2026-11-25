using System.Diagnostics;
using System.Security.Claims;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orient.Admin.Data;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Domain;
using Orient.Infrastructure;
using Orient.Infrastructure.Core;

namespace Orient.Tests.Admin;

/// <summary>
/// Regression tests for the security review findings fixed in the portal (H-01, M-04, L-04). They run the REAL portal
/// services against a throwaway database on the SQL Server 2014 LocalDB engine, created with the production migration
/// runner and dropped afterwards. Employees created here are fixtures inside that throwaway database only.
/// </summary>
public sealed class PortalDbFixture : IAsyncLifetime
{
    public static readonly string Server = Environment.GetEnvironmentVariable("ORIENT_TEST_SQL")
        ?? @"Server=(localdb)\OrientSql2014;Integrated Security=true;TrustServerCertificate=true;Connect Timeout=30";
    public string DbName { get; } = "OrientFieldForce_ADMT_" + Guid.NewGuid().ToString("N")[..12];
    public string ConnectionString { get; private set; } = "";

    public async ValueTask InitializeAsync()
    {
        try { using var p = Process.Start(new ProcessStartInfo("sqllocaldb", "start OrientSql2014") { UseShellExecute = false, CreateNoWindow = true }); p?.WaitForExit(30000); } catch { }
        var exit = await Orient.Database.Program.Main(new[] { "migrate", "--connection", Server, "--create-db", DbName, "--compat", "120",
            "--scripts", Path.Combine(AppContext.BaseDirectory, "Scripts") });
        if (exit != 0) throw new InvalidOperationException("Migration failed: " + exit);
        ConnectionString = new SqlConnectionStringBuilder(Server) { InitialCatalog = DbName }.ConnectionString;
    }

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await using var cn = new SqlConnection(Server);
        await cn.OpenAsync();
        await cn.ExecuteAsync($"ALTER DATABASE [{DbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{DbName}];");
    }

    public async Task<int> EmployeeAsync(string code, string role)
    {
        await using var cn = new SqlConnection(ConnectionString);
        var id = await cn.ExecuteScalarAsync<int>(@"
INSERT dbo.AppEmployee (EmployeeCode, FullName) VALUES (@code, @code);
DECLARE @id INT = CAST(SCOPE_IDENTITY() AS INT);
INSERT dbo.AppUserCredential (EmployeeID, PasswordHash, MustChangePassword, IsPortalUser, IsMobileUser) VALUES (@id, 'x', 0, 1, 1);
INSERT dbo.AppUserRole (EmployeeID, RoleID) SELECT @id, RoleID FROM dbo.AppRole WHERE RoleName = @role;
SELECT @id;", new { code, role });
        return id;
    }

    public async Task<HashSet<string>> PermissionsOfRoleAsync(string role)
    {
        await using var cn = new SqlConnection(ConnectionString);
        return (await cn.QueryAsync<string>(@"SELECT p.PermissionCode FROM dbo.AppRole r JOIN dbo.AppRolePermission rp ON rp.RoleID = r.RoleID
JOIN dbo.AppPermission p ON p.PermissionID = rp.PermissionID WHERE r.RoleName = @role", new { role })).ToHashSet();
    }
}

public sealed class PortalSecurityTests(PortalDbFixture f) : IClassFixture<PortalDbFixture>
{
    private sealed class FakeUser(int id, string role, IReadOnlySet<string> perms) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public int EmployeeId => id;
        public string EmployeeCode => "T" + id;
        public string FullName => "Test";
        public int? DepartmentId => null;
        public string DataScope => "all";
        public bool IsSuperAdmin => role == Roles.SuperAdmin;
        public string? IpAddress => "127.0.0.1";
        public string? UserAgent => "tests";
        public bool Has(string permission) => perms.Contains(permission);
        public IReadOnlySet<string> Permissions => perms;
    }

    /// <summary>"all" scope that still reports unknown employees as inaccessible.</summary>
    private sealed class AllScope(string cs) : IScopeResolver
    {
        public Task<DataScope> GetAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<DataScope> ResolveAsync(ClaimsPrincipal principal, CancellationToken ct = default) => throw new NotSupportedException();
        public async Task<bool> CanAccessEmployeeAsync(int employeeId, CancellationToken ct = default)
        {
            await using var cn = new SqlConnection(cs);
            return await cn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppEmployee WHERE EmployeeID = @employeeId", new { employeeId }) == 1;
        }
    }

    private (EmployeeService Employees, AlertService Alerts) Services(ICurrentUser me)
    {
        var factory = new SqlConnectionFactory(Options.Create(new DatabaseOptions { ConnectionString = f.ConnectionString }));
        var db = new Db(factory);
        var audit = new PortalAudit(me, new SqlAuditWriter(factory, NullLogger<SqlAuditWriter>.Instance),
            new Orient.Infrastructure.Audit.SqlAuditEventWriter(factory, NullLogger<Orient.Infrastructure.Audit.SqlAuditEventWriter>.Instance));
        var scopes = new AllScope(f.ConnectionString);
        var settings = new SqlSettingsProvider(factory, new MemoryCache(new MemoryCacheOptions()));
        return (new EmployeeService(db, audit, me, new Argon2PasswordHasher(), settings, scopes), new AlertService(db, audit, me, scopes));
    }

    [Fact]
    public async Task H01_HR_manager_cannot_reset_SuperAdmin_password_or_deactivate_SuperAdmin()
    {
        var ct = TestContext.Current.CancellationToken;
        var super = await f.EmployeeAsync("SA" + Guid.NewGuid().ToString("N")[..6], Roles.SuperAdmin);
        var hr = await f.EmployeeAsync("HR" + Guid.NewGuid().ToString("N")[..6], Roles.HRManager);
        var me = new FakeUser(hr, Roles.HRManager, await f.PermissionsOfRoleAsync(Roles.HRManager));
        var (employees, _) = Services(me);

        var reset = await Assert.ThrowsAsync<ReviewException>(() => employees.ResetPasswordAsync(super, "takeover attempt", null, ct));
        Assert.Contains("SuperAdmin", reset.Message);
        await Assert.ThrowsAsync<ReviewException>(() => employees.SetActiveAsync(super, false, "takeover attempt", ct));

        await using var cn = new SqlConnection(f.ConnectionString);
        Assert.Equal("x", await cn.ExecuteScalarAsync<string>("SELECT PasswordHash FROM dbo.AppUserCredential WHERE EmployeeID = @super", new { super }));
        Assert.True(await cn.ExecuteScalarAsync<bool>("SELECT IsActive FROM dbo.AppEmployee WHERE EmployeeID = @super", new { super }));
    }

    [Fact]
    public async Task H01_Admin_cannot_reset_a_peer_with_permissions_the_caller_lacks_but_can_reset_an_ordinary_employee()
    {
        var ct = TestContext.Current.CancellationToken;
        var hrPerms = await f.PermissionsOfRoleAsync(Roles.HRManager);
        var adminPerms = await f.PermissionsOfRoleAsync(Roles.Admin);
        var hr = await f.EmployeeAsync("HR" + Guid.NewGuid().ToString("N")[..6], Roles.HRManager);
        var admin = await f.EmployeeAsync("AD" + Guid.NewGuid().ToString("N")[..6], Roles.Admin);
        var worker = await f.EmployeeAsync("EM" + Guid.NewGuid().ToString("N")[..6], Roles.Employee);

        var (hrEmployees, _) = Services(new FakeUser(hr, Roles.HRManager, hrPerms));
        if (adminPerms.Except(hrPerms).Any())
            await Assert.ThrowsAsync<ReviewException>(() => hrEmployees.ResetPasswordAsync(admin, "escalation attempt", null, ct));

        var issued = await hrEmployees.ResetPasswordAsync(worker, "employee forgot password", null, ct);
        Assert.True(issued.TemporaryPassword.Length >= 12);
        await using var cn = new SqlConnection(f.ConnectionString);
        Assert.True(await cn.ExecuteScalarAsync<bool>("SELECT MustChangePassword FROM dbo.AppUserCredential WHERE EmployeeID = @worker", new { worker }));
    }

    private AuthService Auth(ICurrentUser me)
    {
        var factory = new SqlConnectionFactory(Options.Create(new DatabaseOptions { ConnectionString = f.ConnectionString }));
        var db = new Db(factory);
        return new AuthService(new AccountRepository(db), new Argon2PasswordHasher(), new SqlSettingsProvider(factory, new MemoryCache(new MemoryCacheOptions())),
            new PortalAudit(me, new SqlAuditWriter(factory, NullLogger<SqlAuditWriter>.Instance),
                new Orient.Infrastructure.Audit.SqlAuditEventWriter(factory, NullLogger<Orient.Infrastructure.Audit.SqlAuditEventWriter>.Instance)), db, NullLogger<AuthService>.Instance);
    }

    [Fact]
    public async Task L01_L02_Locked_account_looks_like_a_wrong_password_and_change_password_counts_failures()
    {
        var ct = TestContext.Current.CancellationToken;
        var code = "LK" + Guid.NewGuid().ToString("N")[..6];
        var id = await f.EmployeeAsync(code, Roles.Employee);
        await using var cn = new SqlConnection(f.ConnectionString);
        await cn.ExecuteAsync("UPDATE dbo.AppUserCredential SET PasswordHash = @h WHERE EmployeeID = @id", new { h = new Argon2PasswordHasher().Hash("Right#Pass123"), id });
        var auth = Auth(new FakeUser(id, Roles.Employee, new HashSet<string>()));

        // L-02: wrong current passwords on change-password count towards the lockout
        for (var i = 0; i < 5; i++)
        {
            var (ok, errors) = await auth.ChangePasswordAsync(id, "Wrong#" + i, "New#Strong2026x", ct);
            Assert.False(ok);
        }
        Assert.True(await cn.ExecuteScalarAsync<bool>("SELECT CASE WHEN LockoutEndUtc > SYSUTCDATETIME() THEN 1 ELSE 0 END FROM dbo.AppUserCredential WHERE EmployeeID = @id", new { id }));
        var (stillLocked, lockedErrors) = await auth.ChangePasswordAsync(id, "Right#Pass123", "New#Strong2026x", ct);
        Assert.False(stillLocked);
        Assert.Contains("locked", lockedErrors[0]);

        // L-01: sign-in to the locked account (even with the right password) answers exactly like an unknown code
        var locked = await auth.LoginAsync(code, "Right#Pass123", "127.0.0.1", "tests", ct);
        var unknown = await auth.LoginAsync("NOPE" + Guid.NewGuid().ToString("N")[..6], "Right#Pass123", "127.0.0.1", "tests", ct);
        Assert.False(locked.Success);
        Assert.Equal(unknown.Error, locked.Error);
        Assert.Equal(1, await cn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppLoginAudit WHERE EmployeeID = @id AND Result = 2", new { id }));
    }

    [Fact]
    public async Task M04_Users_cannot_close_alerts_raised_about_themselves()
    {
        var ct = TestContext.Current.CancellationToken;
        var sup = await f.EmployeeAsync("SU" + Guid.NewGuid().ToString("N")[..6], Roles.Admin);
        var other = await f.EmployeeAsync("EM" + Guid.NewGuid().ToString("N")[..6], Roles.Employee);
        await using var cn = new SqlConnection(f.ConnectionString);
        long Raise(int emp) => cn.QuerySingle<long>("EXEC dbo.usp_AppAlert_Raise @AlertType=@t, @Severity=3, @DedupKey=@k, @Title=N'test', @Message=N'test', @EmployeeID=@emp",
            new { t = (short)AlertType.FuelFraudRisk, k = "test:" + Guid.NewGuid(), emp });
        var aboutMe = Raise(sup);
        var aboutOther = Raise(other);

        var (_, alerts) = Services(new FakeUser(sup, Roles.Admin, await f.PermissionsOfRoleAsync(Roles.Admin)));
        await Assert.ThrowsAsync<ReviewException>(() => alerts.UpdateAlertAsync(aboutMe, AlertStatus.Dismissed, "not me", ct));
        await alerts.UpdateAlertAsync(aboutOther, AlertStatus.Resolved, "checked with employee", ct);

        Assert.Equal(1, await cn.ExecuteScalarAsync<int>("SELECT Status FROM dbo.AppAlert WHERE AlertID = @aboutMe", new { aboutMe }));
        Assert.Equal(3, await cn.ExecuteScalarAsync<int>("SELECT Status FROM dbo.AppAlert WHERE AlertID = @aboutOther", new { aboutOther }));
    }
}
