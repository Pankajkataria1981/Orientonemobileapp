using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Orient.Contracts;
using Orient.Contracts.Auth;
using Orient.Domain;

namespace Orient.Tests.E2E;

/// <summary>
/// End-to-end smoke tests against a REAL deployed API (UAT / go-live verification). Skipped unless configured:
///   ORIENT_E2E_BASEURL        e.g. https://172.16.26.105:5443/
///   ORIENT_E2E_EMPLOYEE_CODE  a dedicated UAT employee (password already changed)
///   ORIENT_E2E_PASSWORD
///   ORIENT_E2E_DEVICE_ID      GUID of an approved UAT device registration for that employee
///   ORIENT_E2E_ALLOW_WRITES   "true" to also submit one attendance record (creates real data — UAT only)
/// Run: dotnet test --project tests/Orient.Tests.E2E
/// </summary>
public class DeployedSmokeTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static string? Env(string name) => Environment.GetEnvironmentVariable(name);

    private static HttpClient? Client()
    {
        var url = Env("ORIENT_E2E_BASEURL");
        if (string.IsNullOrWhiteSpace(url)) return null;
        var http = new HttpClient { BaseAddress = new Uri(url.EndsWith('/') ? url : url + "/"), Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.Add(ApiRoutes.AppVersionHeader, "e2e");
        return http;
    }

    [Fact]
    public async Task Health_and_company_profile_are_served()
    {
        using var http = Client();
        if (http is null) { Assert.Skip("ORIENT_E2E_BASEURL not set."); return; }
        var ct = TestContext.Current.CancellationToken;

        using var health = await http.GetAsync(ApiRoutes.Common.Health, ct);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        var company = await http.GetFromJsonAsync<CompanyProfileDto>(ApiRoutes.Settings.Company, Json, ct);
        Assert.False(string.IsNullOrWhiteSpace(company?.CompanyName));
    }

    [Fact]
    public async Task Employee_can_sign_in_and_download_settings()
    {
        using var http = Client();
        var code = Env("ORIENT_E2E_EMPLOYEE_CODE");
        var pwd = Env("ORIENT_E2E_PASSWORD");
        if (http is null || code is null || pwd is null || !Guid.TryParse(Env("ORIENT_E2E_DEVICE_ID"), out var deviceId))
        { Assert.Skip("E2E credentials not configured."); return; }
        var ct = TestContext.Current.CancellationToken;

        var login = await LoginAsync(http, code, pwd, deviceId, ct);
        Assert.Equal(LoginResultCode.Success, login.Result);
        Assert.False(login.MustChangePassword, "Use a UAT account whose temporary password has been changed.");
        Assert.True(login.OfflineUntilUtc > DateTime.UtcNow);
        http.DefaultRequestHeaders.Authorization = new("Bearer", login.AccessToken);
        http.DefaultRequestHeaders.Add(ApiRoutes.DeviceIdHeader, deviceId.ToString());

        var settings = await http.GetFromJsonAsync<SettingsResponse>(ApiRoutes.Settings.Get, Json, ct);
        Assert.NotNull(settings);
        Assert.True(settings.Values.ContainsKey(SettingKeys.GPSUpdateIntervalSeconds));

        // Refresh rotation works end-to-end.
        using var refresh = await http.PostAsJsonAsync(ApiRoutes.Auth.Refresh, new RefreshRequest { RefreshToken = login.RefreshToken!, DeviceId = deviceId }, Json, ct);
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);

        if (Env("ORIENT_E2E_ALLOW_WRITES") == "true")
        {
            var allowed = login.Employee?.AllowedAttendanceCategories ?? Array.Empty<AttendanceCategory>();
            Assert.True(allowed.Count > 0, "UAT employee has no allowed attendance categories configured in the portal.");
            var id = Guid.NewGuid();
            var req = new AttendanceSubmitRequest
            {
                AttendanceId = id, Category = allowed[0], DeviceCaptureTimeUtc = DateTime.UtcNow,
                ReportingLocationId = login.Employee!.ReportingLocations.FirstOrDefault()?.LocationId,
                Remarks = "E2E smoke test (UAT)", Location = null // no fabricated coordinates: server must flag GPS_MISSING
            };
            using var first = await http.PostAsJsonAsync(ApiRoutes.Attendance.Mark, req, Json, ct);
            using var second = await http.PostAsJsonAsync(ApiRoutes.Attendance.Mark, req, Json, ct);
            Assert.True(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync(ct));
            var r2 = await second.Content.ReadFromJsonAsync<SubmitResult>(Json, ct);
            Assert.True(r2!.AlreadyExisted, "Re-sending the same AttendanceId must be idempotent.");
        }
    }

    private static async Task<LoginResponse> LoginAsync(HttpClient http, string code, string pwd, Guid deviceId, CancellationToken ct)
    {
        using var resp = await http.PostAsJsonAsync(ApiRoutes.Auth.Login, new LoginRequest
        {
            EmployeeCode = code, Password = pwd,
            Device = new DeviceInfo { DeviceId = deviceId, Platform = "android", Manufacturer = "E2E", Model = "SmokeTest", OsVersion = "n/a", AppVersion = "e2e" }
        }, Json, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        Assert.True(resp.IsSuccessStatusCode, $"Login failed: {(int)resp.StatusCode} {body}");
        return JsonSerializer.Deserialize<LoginResponse>(body, Json)!;
    }
}
