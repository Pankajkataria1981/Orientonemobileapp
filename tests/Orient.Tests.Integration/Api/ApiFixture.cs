using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Orient.API.Hosting;
using Orient.Application.Abstractions;
using Orient.Contracts.Auth;
using Orient.Domain;
using Orient.Infrastructure.Core;
using Orient.Infrastructure.Services;

namespace Orient.Tests.Integration.Api;

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<ApiFixture>
{
    public const string Name = "api-sql2014";
}

/// <summary>
/// Creates a throwaway database OrientFieldForce_IT_&lt;guid&gt; on the real SQL Server 2014 LocalDB engine (OrientSql2014) with the
/// production migration runner, hosts Orient.API in-process (WebApplicationFactory) and drops the database afterwards.
/// Employees/vehicles created by tests are fixtures inside this throwaway database only.
/// Override the server with ORIENT_TEST_SQL (e.g. "Server=myhost;Integrated Security=true;TrustServerCertificate=true").
/// </summary>
public sealed class ApiFixture : IAsyncLifetime
{
    public static readonly string ServerConnection = Environment.GetEnvironmentVariable("ORIENT_TEST_SQL")
        ?? @"Server=(localdb)\OrientSql2014;Integrated Security=true;TrustServerCertificate=true;Connect Timeout=30";
    public static readonly JsonSerializerOptions Json = ApiJson.Options;

    public string DbName { get; } = "OrientFieldForce_IT_" + Guid.NewGuid().ToString("N")[..12];
    public string ConnectionString { get; private set; } = "";
    public string EvidenceRoot { get; } = Path.Combine(Path.GetTempPath(), "orient-it-" + Guid.NewGuid().ToString("N")[..8]);
    public WebApplicationFactory<Program> Factory { get; private set; } = null!;
    private int _seq;

    public async ValueTask InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("ORIENT_TEST_SQL") is null)
        {
            try { using var p = Process.Start(new ProcessStartInfo("sqllocaldb", "start OrientSql2014") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }); p?.WaitForExit(30000); }
            catch { /* instance may already be running or sqllocaldb missing: the migration below reports the real problem */ }
        }
        var exit = await Orient.Database.Program.Main(new[]
        {
            "migrate", "--connection", ServerConnection, "--create-db", DbName, "--compat", "120",
            "--scripts", Path.Combine(AppContext.BaseDirectory, "Scripts")
        });
        if (exit != 0) throw new InvalidOperationException($"Migration of {DbName} failed with exit code {exit}.");
        ConnectionString = new SqlConnectionStringBuilder(ServerConnection) { InitialCatalog = DbName, ConnectTimeout = 10 }.ConnectionString;
        Directory.CreateDirectory(EvidenceRoot);
        Factory = CreateFactory(ConnectionString);
        _ = Factory.Server; // start
    }

    public WebApplicationFactory<Program> CreateFactory(string connectionString) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("Database:ConnectionString", connectionString);
            b.UseSetting("Jwt:SigningKey", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            b.UseSetting("EvidenceStorage:RootPath", EvidenceRoot);
            b.UseSetting("SalarySlipStorage:RootPath", Path.Combine(EvidenceRoot, "salary-slips"));
            b.UseSetting("Ollama:Enabled", "false");
            b.UseSetting("Api:AvScannerPath", ""); // the real Defender scan has its own test (Antivirus_scanner_auto_detects_Defender...)
            b.UseSetting("RateLimiting:AuthPermitPerMinute", "1000");
            b.UseSetting("RateLimiting:IngestBurst", "1000");
            b.UseSetting("RateLimiting:IngestTokensPerMinute", "1000");
            b.UseSetting("Logging:LogLevel:Default", "Warning");
            // Worker services (verification processor etc.) in the same container so tests can drive them against the same DB.
            b.ConfigureServices((ctx, services) => Orient.Infrastructure.ServiceRegistration.AddOrientWorkerServices(services, ctx.Configuration));
        });

    public async ValueTask DisposeAsync()
    {
        Factory?.Dispose();
        SqlConnection.ClearAllPools();
        try
        {
            await using var cn = new SqlConnection(ServerConnection);
            await cn.OpenAsync();
            await cn.ExecuteAsync($"IF DB_ID('{DbName}') IS NOT NULL BEGIN ALTER DATABASE [{DbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{DbName}]; END");
        }
        catch { /* best effort cleanup */ }
        try { Directory.Delete(EvidenceRoot, true); } catch { /* best effort */ }
    }

    // ------------------------------------------------------------------ data helpers (fixtures inside the throwaway DB)
    public string NextCode(string prefix) => $"{prefix}{Interlocked.Increment(ref _seq):D4}";

    public async Task<SqlConnection> OpenAsync()
    {
        var cn = new SqlConnection(ConnectionString);
        await cn.OpenAsync();
        return cn;
    }

    public async Task<int> CreateDepartmentAsync(string code)
    {
        await using var cn = await OpenAsync();
        return await cn.ExecuteScalarAsync<int>("INSERT dbo.AppDepartment (DepartmentCode, DepartmentName) OUTPUT inserted.DepartmentID VALUES (@code, @code)", new { code });
    }

    public async Task<int> CreateEmployeeAsync(string code, string password, string role = Roles.Employee, bool mustChange = false, int? departmentId = null,
        int? managerId = null)
    {
        var hash = new Argon2PasswordHasher().Hash(password);
        await using var cn = await OpenAsync();
        var id = await cn.ExecuteScalarAsync<int>("""
            INSERT dbo.AppEmployee (EmployeeCode, FullName, DepartmentID, ManagerEmployeeID, Mobile, IsFieldEmployee, IsActive)
            OUTPUT inserted.EmployeeID VALUES (@code, @name, @dept, @manager, '9876543210', 1, 1)
            """, new { code, name = "Test " + code, dept = departmentId ?? await cn.ExecuteScalarAsync<int>("SELECT DepartmentID FROM dbo.AppDepartment WHERE DepartmentCode = N'HO'"), manager = managerId });
        await cn.ExecuteAsync("""
            INSERT dbo.AppUserCredential (EmployeeID, PasswordHash, MustChangePassword, IsPortalUser, IsMobileUser) VALUES (@id, @hash, @mustChange, 0, 1);
            INSERT dbo.AppPasswordHistory (EmployeeID, PasswordHash, ChangeReason) VALUES (@id, @hash, 'Initial');
            INSERT dbo.AppUserRole (EmployeeID, RoleID) SELECT @id, RoleID FROM dbo.AppRole WHERE RoleName = @role;
            """, new { id, hash, mustChange, role });
        return id;
    }

    public async Task SetSettingAsync(string key, string value)
    {
        await using var cn = await OpenAsync();
        await cn.ExecuteAsync("dbo.usp_AppSettings_Set", new { SettingKey = key, SettingValue = value, Reason = "integration test" }, commandType: System.Data.CommandType.StoredProcedure);
        Factory.Services.GetRequiredService<ISettingsProvider>().Invalidate();
    }

    public async Task<T> ScalarAsync<T>(string sql, object? args = null)
    {
        await using var cn = await OpenAsync();
        return (await cn.ExecuteScalarAsync<T>(sql, args))!;
    }

    public async Task ExecAsync(string sql, object? args = null)
    {
        await using var cn = await OpenAsync();
        await cn.ExecuteAsync(sql, args);
    }

    /// <summary>Custom role (fixture) with the given scope and permission codes; returns the RoleID.</summary>
    public async Task<int> CreateRoleAsync(string name, string scope, params string[] codes)
    {
        await using var cn = await OpenAsync();
        var id = await cn.ExecuteScalarAsync<int>("INSERT dbo.AppRole (RoleName, DataScope, Description) OUTPUT inserted.RoleID VALUES (@name, @scope, N'integration test')",
            new { name, scope });
        await cn.ExecuteAsync("INSERT dbo.AppRolePermission (RoleID, PermissionID) SELECT @id, PermissionID FROM dbo.AppPermission WHERE PermissionCode IN @codes", new { id, codes });
        return id;
    }

    /// <summary>Adds a second role to an employee (fixture) and drops the cached permissions.</summary>
    public async Task AddRoleAsync(int employeeId, string role)
    {
        await ExecAsync("INSERT dbo.AppUserRole (EmployeeID, RoleID) SELECT @employeeId, RoleID FROM dbo.AppRole WHERE RoleName = @role; EXEC dbo.usp_AppAccess_Touch @EmployeeID = @employeeId;",
            new { employeeId, role });
        EvictAccess(employeeId);
    }

    /// <summary>Simulates "another process changed the access" (portal/SQL): drops this API's cached permissions (cache ≤ 30 s otherwise).</summary>
    public void EvictAccess(int employeeId) => Factory.Services.GetRequiredService<Orient.Infrastructure.Access.IPermissionResolver>().Evict(employeeId);

    public void InvalidateDevice(Guid deviceId)
    {
        using var scope = Factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<DeviceService>().Invalidate(deviceId);
    }

    public static DeviceInfo Device(Guid? id = null) => new()
    {
        DeviceId = id ?? Guid.NewGuid(), Platform = "android", Manufacturer = "IntegrationTest", Model = "TestRunner", OsVersion = "14", AppVersion = "1.0.0", AppBuild = 1
    };

    public async Task<(HttpResponseMessage Response, LoginResponse? Body)> LoginAsync(string code, string password, Guid deviceId, HttpClient? client = null)
    {
        client ??= Factory.CreateClient();
        var resp = await client.PostAsJsonAsync("api/v1/auth/login", new LoginRequest { EmployeeCode = code, Password = password, Device = Device(deviceId) }, Json);
        return (resp, resp.IsSuccessStatusCode ? await resp.Content.ReadFromJsonAsync<LoginResponse>(Json) : null);
    }

    public HttpClient Client(string? accessToken = null, DateTime? deviceClock = null)
    {
        var c = Factory.CreateClient();
        if (accessToken is not null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (deviceClock is { } dc) c.DefaultRequestHeaders.Add("X-Device-Clock-Utc", dc.ToString("O"));
        return c;
    }

    /// <summary>Creates an employee, logs in on a fresh device and returns an authenticated client.</summary>
    public async Task<Session> NewSessionAsync(string role = Roles.Employee, int? departmentId = null, int? managerId = null, string prefix = "E")
    {
        var code = NextCode(prefix);
        const string password = "Initial#Pass123";
        var id = await CreateEmployeeAsync(code, password, role, false, departmentId, managerId);
        var deviceId = Guid.NewGuid();
        var (resp, body) = await LoginAsync(code, password, deviceId);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"Login failed: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
        return new Session(id, code, password, deviceId, body!, Client(body!.AccessToken));
    }
}

public sealed record Session(int EmployeeId, string Code, string Password, Guid DeviceId, LoginResponse Login, HttpClient Http);
