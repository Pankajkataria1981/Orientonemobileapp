using System.Net;
using Microsoft.Data.SqlClient;
using Dapper;
using Orient.Contracts;
using Orient.Contracts.Auth;
using Orient.Domain;

namespace Orient.Tests.Integration.Api;

[Collection(ApiCollection.Name)]
public sealed class ScopeAndResilienceTests(ApiFixture f)
{
    [Fact]
    public async Task Employee_cannot_read_another_employees_route_or_live_location_but_their_supervisor_can()
    {
        var dept = await f.CreateDepartmentAsync(f.NextCode("D"));
        var supervisor = await f.NewSessionAsync(Roles.Supervisor, dept, prefix: "SUP");
        var employeeB = await f.NewSessionAsync(Roles.Employee, dept, supervisor.EmployeeId, prefix: "EB");
        var employeeA = await f.NewSessionAsync(Roles.Employee, dept, prefix: "EA");
        var otherSupervisor = await f.NewSessionAsync(Roles.Supervisor, dept, prefix: "OS");

        var now = DateTime.UtcNow;
        await employeeB.Http.PostJson("api/v1/tracking/gps-batch", new GpsBatchRequest
        {
            BatchId = Guid.NewGuid(),
            Points = new[] { new GpsPointDto { GpsEventId = Guid.NewGuid(), Latitude = 19.07, Longitude = 72.87, AccuracyMeters = 8, DeviceCaptureTimeUtc = now.AddMinutes(-3) } }
        });
        var url = $"api/v1/tracking/route?employeeId={employeeB.EmployeeId}&fromUtc={now.AddHours(-1):O}&toUtc={now:O}";

        var byA = await employeeA.Http.GetAsync(url);
        Assert.Equal(HttpStatusCode.Forbidden, byA.StatusCode);
        Assert.Equal(ErrorCodes.Forbidden, await byA.CodeAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await employeeA.Http.GetAsync("api/v1/tracking/latest")).StatusCode); // no tracking.view.live
        Assert.Equal(HttpStatusCode.Forbidden, (await otherSupervisor.Http.GetAsync(url)).StatusCode);              // not their team

        var bySupervisor = await supervisor.Http.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, bySupervisor.StatusCode);
        Assert.Single((await bySupervisor.Read<RouteResponse>()).Points);
        Assert.True(await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppDataAccessLog WHERE ViewerEmployeeID = @v AND SubjectEmployeeID = @s AND AccessType = 'RouteHistory'",
            new { v = supervisor.EmployeeId, s = employeeB.EmployeeId }) == 1);

        var live = await (await supervisor.Http.GetAsync("api/v1/tracking/latest")).Read<List<LiveLocationDto>>();
        Assert.Contains(live, l => l.EmployeeId == employeeB.EmployeeId && l.Latitude is not null);
        Assert.DoesNotContain(live, l => l.EmployeeId == employeeA.EmployeeId);

        // Own route is always allowed
        Assert.Equal(HttpStatusCode.OK, (await employeeB.Http.GetAsync(url)).StatusCode);

        // Supervisor plans a visit for B (scoped), not for A
        var plan = new VisitPlanRequest { AssignmentId = Guid.NewGuid(), AssignedEmployeeId = employeeB.EmployeeId, VisitTypeId = 1, PartyName = "Planned Party",
            PlannedDateLocal = DateTime.UtcNow.Date.AddDays(1), PlannedTimeLocal = "10:30" };
        Assert.Equal(HttpStatusCode.OK, (await supervisor.Http.PostJson("api/v1/visits/plan", plan)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await supervisor.Http.PostJson("api/v1/visits/plan", plan with { AssignmentId = Guid.NewGuid(), AssignedEmployeeId = employeeA.EmployeeId })).StatusCode);
        var assigned = await (await employeeB.Http.GetAsync("api/v1/visits/assigned")).Read<List<VisitAssignmentDto>>();
        Assert.Contains(assigned, a => a.AssignmentId == plan.AssignmentId && a.PlannedTimeLocal == "10:30");
        Assert.Equal(HttpStatusCode.Forbidden, (await employeeA.Http.PostJson("api/v1/visits/plan", plan with { AssignmentId = Guid.NewGuid() })).StatusCode);
    }

    [Fact]
    public async Task Team_scoped_manager_gets_only_team_rows_and_no_department_wide_totals()
    {
        // Security review L-07
        var dept = await f.CreateDepartmentAsync(f.NextCode("D"));
        var supervisor = await f.NewSessionAsync(Roles.Supervisor, dept, prefix: "SUP");
        var mine = await f.NewSessionAsync(Roles.Employee, dept, supervisor.EmployeeId, prefix: "TM");
        var other = await f.NewSessionAsync(Roles.Employee, dept, prefix: "NT");
        await mine.Http.PostJson("api/v1/attendance", TestData.Attendance());
        await other.Http.PostJson("api/v1/attendance", TestData.Attendance());
        var http = supervisor.Http; // Supervisor: data scope "team", holds report.view (seed)

        var today = await f.ScalarAsync<DateTime>("SELECT CAST(MAX(AttendanceDateLocal) AS DATETIME) FROM dbo.AppAttendance WHERE EmployeeID = @id", new { id = mine.EmployeeId });
        var daily = await http.GetAsync($"api/v1/reports/daily-attendance?dateLocal={today:yyyy-MM-dd}"); // JSON: Supervisor has report.view but not report.export
        Assert.Equal(HttpStatusCode.OK, daily.StatusCode);
        var csv = await daily.Content.ReadAsStringAsync();
        Assert.Contains(mine.Code, csv);
        Assert.DoesNotContain(other.Code, csv);

        var kpis = await http.GetAsync($"api/v1/reports/dashboard-kpis?dateLocal={today:yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.Forbidden, kpis.StatusCode);
    }

    [Fact]
    public async Task Reviewer_decision_is_recorded_and_own_records_cannot_be_self_approved()
    {
        var admin = await f.NewSessionAsync(Roles.Admin, prefix: "ADM");
        var emp = await f.NewSessionAsync();
        var att = TestData.Attendance();
        await emp.Http.PostJson("api/v1/attendance", att);
        var decision = await admin.Http.PostJson($"api/v1/attendance/{att.AttendanceId}/verify", new ReviewDecisionRequest { Decision = VerificationStatus.Verified, Remarks = "Checked with supervisor" });
        Assert.Equal(HttpStatusCode.OK, decision.StatusCode);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppApprovalHistory WHERE OwnerID = @id AND ToStatus = 2", new { id = att.AttendanceId }));
        Assert.Equal(HttpStatusCode.Forbidden, (await emp.Http.PostJson($"api/v1/attendance/{att.AttendanceId}/verify", new ReviewDecisionRequest { Decision = VerificationStatus.Verified, Remarks = "self" })).StatusCode);

        var own = TestData.Attendance();
        await admin.Http.PostJson("api/v1/attendance", own);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.Http.PostJson($"api/v1/attendance/{own.AttendanceId}/verify", new ReviewDecisionRequest { Decision = VerificationStatus.Verified, Remarks = "self approve" })).StatusCode);

        var report = await admin.Http.GetAsync($"api/v1/reports/daily-attendance?dateLocal={DateTime.UtcNow:yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.OK, report.StatusCode);
        var csv = await admin.Http.GetAsync($"api/v1/reports/sync-health?format=csv");
        Assert.Equal("text/csv", csv.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.Forbidden, (await emp.Http.GetAsync("api/v1/reports/daily-attendance")).StatusCode);
    }

    [Fact]
    public async Task Settings_heartbeat_and_notifications()
    {
        var s = await f.NewSessionAsync();
        var settings = await (await s.Http.GetAsync("api/v1/settings")).Read<SettingsResponse>();
        Assert.True(settings.Values.ContainsKey(SettingKeys.GPSUpdateIntervalSeconds));
        Assert.False(settings.Values.ContainsKey(SettingKeys.MaxFailedLogins)); // not employee-visible
        var notModified = await (await s.Http.GetAsync($"api/v1/settings?knownVersion={settings.Version}")).Read<SettingsResponse>();
        Assert.True(notModified.NotModified);

        var hb = await (await s.Http.PostJson("api/v1/sync/heartbeat", new DeviceHeartbeatRequest
        {
            DeviceId = s.DeviceId, DeviceTimeUtc = DateTime.UtcNow, PendingTransactions = 2, LocationPermissionGranted = true, BackgroundLocationGranted = true,
            LocationServicesEnabled = true, AppVersion = "1.0.0", Signals = new DeviceSignals { BatteryPercent = 55 }
        })).Read<DeviceHeartbeatResponse>();
        Assert.Equal(DeviceStatus.Approved, hb.DeviceStatus);
        Assert.False(hb.ForceLogout);
        Assert.Equal(2, await f.ScalarAsync<int>("SELECT PendingTransactions FROM dbo.AppDeviceRegistration WHERE DeviceID = @d", new { d = s.DeviceId }));

        await f.ExecAsync("INSERT dbo.AppNotification (EmployeeID, Title, Body) VALUES (@e, N'Hello', N'Body')", new { e = s.EmployeeId });
        var list = await (await s.Http.GetAsync("api/v1/notifications")).Read<List<NotificationDto>>();
        var n = Assert.Single(list);
        Assert.Equal(HttpStatusCode.NoContent, (await s.Http.PostAsync($"api/v1/notifications/{n.NotificationId}/read", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await s.Http.PostAsync($"api/v1/notifications/{n.NotificationId + 100000}/read", null)).StatusCode);

        var company = await f.Client().GetAsync("api/v1/settings/company");
        Assert.Equal(HttpStatusCode.OK, company.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client().GetAsync("api/v1/settings/company/logo")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Client().GetAsync("api/v1/app/latest?platform=android&versionCode=1")).StatusCode);
        Assert.False((await (await s.Http.GetAsync("api/v1/app/latest?platform=android&versionCode=1")).Read<LatestAppResponse>()).UpdateAvailable);
    }

    [Fact]
    public async Task Sql_server_unreachable_returns_503_not_500()
    {
        // Closed TCP port: the connection attempt fails fast exactly like an unreachable SQL Server.
        using var down = f.CreateFactory("Server=tcp:127.0.0.1,1;Database=Nope;User ID=x;Password=y;Connect Timeout=2;TrustServerCertificate=true");
        var resp = await down.CreateClient().PostJson("api/v1/auth/login", new LoginRequest { EmployeeCode = "ANY", Password = "Any#Pass123", Device = ApiFixture.Device() });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
        Assert.Equal(ErrorCodes.DatabaseUnavailable, await resp.CodeAsync());
        Assert.True(resp.Headers.RetryAfter is not null);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("SqlException", body);
        Assert.DoesNotContain("   at ", body);
    }

    [Fact]
    public async Task Api_recovers_when_the_database_comes_back()
    {
        var s = await f.NewSessionAsync();
        Assert.Equal(HttpStatusCode.OK, (await s.Http.GetAsync("api/v1/attendance/mine")).StatusCode);
        await using (var master = new SqlConnection(ApiFixture.ServerConnection))
        {
            await master.OpenAsync();
            try
            {
                await master.ExecuteAsync($"ALTER DATABASE [{f.DbName}] SET OFFLINE WITH ROLLBACK IMMEDIATE");
                SqlConnection.ClearAllPools();
                var during = await s.Http.GetAsync("api/v1/attendance/mine");
                Assert.Equal(HttpStatusCode.ServiceUnavailable, during.StatusCode);
                Assert.Equal(ErrorCodes.DatabaseUnavailable, await during.CodeAsync());
            }
            finally
            {
                await master.ExecuteAsync($"ALTER DATABASE [{f.DbName}] SET ONLINE");
            }
        }
        SqlConnection.ClearAllPools();
        HttpStatusCode last = 0;
        for (var i = 0; i < 20 && last != HttpStatusCode.OK; i++)
        {
            last = (await s.Http.GetAsync("api/v1/attendance/mine")).StatusCode;
            if (last != HttpStatusCode.OK) await Task.Delay(500);
        }
        Assert.Equal(HttpStatusCode.OK, last);
        Assert.Equal(HttpStatusCode.OK, (await s.Http.PostJson("api/v1/attendance", TestData.Attendance())).StatusCode);
    }
}
