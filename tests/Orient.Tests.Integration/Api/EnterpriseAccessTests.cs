using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Operations;

namespace Orient.Tests.Integration.Api;

/// <summary>Access control (M1), central audit (M5) and device security on the real SQL 2014 database.</summary>
[Collection(ApiCollection.Name)]
public sealed class EnterpriseAccessTests(ApiFixture f)
{
    private static string[] Keys(MyAccessResponse a) => a.Menu.Select(m => m.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task Employee_with_only_leave_permissions_gets_403_on_field_endpoints_and_menu_shows_only_leave_salary_inbox()
    {
        var role = "LeaveOnly" + f.NextCode("R");
        await f.CreateRoleAsync(role, "self", Permissions.MobileUse, Permissions.LeaveApply, Permissions.LeaveOwn, Permissions.LeaveWithdraw,
            Permissions.SalarySlipOwn, Permissions.BroadcastView);
        var s = await f.NewSessionAsync(role, prefix: "LO");

        var denied = new List<HttpResponseMessage>
        {
            await s.Http.PostJson("api/v1/attendance", TestData.Attendance()),
            await s.Http.GetAsync("api/v1/attendance/mine"),
            await s.Http.PostJson("api/v1/duty/start", new DutyStartRequest { DutySessionId = Guid.NewGuid(), DeviceStartTimeUtc = DateTime.UtcNow, Location = TestData.Fix() }),
            await s.Http.PostJson("api/v1/tracking/gps-batch", new GpsBatchRequest { BatchId = Guid.NewGuid(), Points = Array.Empty<GpsPointDto>() }),
            await s.Http.PostJson("api/v1/visits", new VisitCreateRequest { VisitId = Guid.NewGuid(), VisitTypeId = 1, PartyName = "x", DeviceCreatedUtc = DateTime.UtcNow }),
            await s.Http.GetAsync("api/v1/visits/mine"),
            await s.Http.GetAsync("api/v1/fuel/mine"),
            await s.Http.GetAsync("api/v1/fuel/vehicles"),
        };
        foreach (var r in denied)
        {
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
            Assert.Equal(ErrorCodes.Forbidden, await r.CodeAsync());
        }
        Assert.True(await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppAuditEvent WHERE EmployeeID = @id AND EventResult = 'Denied'", new { id = s.EmployeeId }) >= denied.Count);

        var access = await (await s.Http.GetAsync("api/v1/access/me")).Read<MyAccessResponse>();
        Assert.Equal(new[] { MenuKeys.Inbox, MenuKeys.LeaveApply, MenuKeys.LeaveMine, MenuKeys.PendingUploads, MenuKeys.SalarySlips, MenuKeys.Settings }, Keys(access));
        Assert.DoesNotContain(Permissions.AttendanceMark, access.Permissions);
        Assert.True(access.ValidUntilUtc > DateTime.UtcNow.AddHours(71));
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppDevicePermissionSnapshot WHERE EmployeeID = @e AND DeviceID = @d AND PermissionsHash = @h",
            new { e = s.EmployeeId, d = s.DeviceId, h = access.PermissionsHash }));
        // leave endpoints work
        Assert.Equal(HttpStatusCode.OK, (await s.Http.GetAsync("api/v1/leave/masters")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await s.Http.GetAsync("api/v1/broadcasts/inbox")).StatusCode);
    }

    [Fact]
    public async Task Mobile_login_requires_the_effective_app_permission_and_supervisor_role_has_it()
    {
        // Deny unless permitted: a deny override of mobile.use blocks the app even though IsMobileUser = 1.
        var code = f.NextCode("MU");
        var id = await f.CreateEmployeeAsync(code, "Mobile#Pass123");
        await f.ExecAsync(@"INSERT dbo.AppUserPermissionOverride (EmployeeID, PermissionID, Effect, Reason, CreatedByEmployeeID)
SELECT @id, PermissionID, 'D', N'App access withdrawn', @id FROM dbo.AppPermission WHERE PermissionCode = 'mobile.use'", new { id });
        var denied = (await f.LoginAsync(code, "Mobile#Pass123", Guid.NewGuid())).Response;
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(ErrorCodes.AccountInactive, await denied.CodeAsync());

        // A manager holding only the Supervisor role can sign in to approve leave (0027) but gets no self-service features.
        var sup = await f.NewSessionAsync(Roles.Supervisor, prefix: "SPV");
        var menu = await (await sup.Http.GetAsync("api/v1/access/me")).Read<MyAccessResponse>();
        Assert.Contains(menu.Permissions, p => p == Permissions.LeaveApproveTeam);
        Assert.DoesNotContain(menu.Permissions, p => p == Permissions.AttendanceMark);
    }

    [Fact]
    public async Task Deny_override_beats_role_grant_takes_effect_without_relogin_and_is_audited()
    {
        var emp = await f.NewSessionAsync(prefix: "DO");
        var admin = await f.NewSessionAsync(Roles.Admin, prefix: "ADM");
        Assert.Equal(HttpStatusCode.OK, (await emp.Http.GetAsync("api/v1/attendance/mine")).StatusCode);
        var before = await (await emp.Http.GetAsync("api/v1/access/me")).Read<MyAccessResponse>();

        var view = await (await admin.Http.GetAsync($"api/v1/access/users/{emp.EmployeeId}")).Read<UserAccessDto>();
        Assert.Contains(view.Permissions, p => p.Code == Permissions.AttendanceMark && p.Inherited && p.Effective);

        var update = await admin.Http.PutAsJsonAsync($"api/v1/access/users/{emp.EmployeeId}", new UpdateUserAccessRequest
        {
            Overrides = new[]
            {
                new PermissionOverrideInput { PermissionCode = Permissions.AttendanceMark, Effect = PermissionEffects.Deny },
                new PermissionOverrideInput { PermissionCode = Permissions.AttendanceHistory, Effect = PermissionEffects.Deny }
            },
            Reason = "Attendance moved to biometric terminal", ExpectedAccessVersion = view.AccessVersion
        }, ApiFixture.Json);
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var result = await update.Read<UpdateUserAccessResult>();
        Assert.DoesNotContain(Permissions.AttendanceMark, result.EffectivePermissions);
        Assert.True(result.AccessVersion > before.AccessVersion);

        // Same token, no re-login: the API evicted its cache, the deny wins over the Employee role grant immediately.
        var blocked = await emp.Http.GetAsync("api/v1/attendance/mine");
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        var after = await (await emp.Http.GetAsync("api/v1/access/me")).Read<MyAccessResponse>();
        Assert.DoesNotContain(MenuKeys.Attendance, Keys(after));
        var hb = await (await emp.Http.PostJson("api/v1/sync/heartbeat", new DeviceHeartbeatRequest { DeviceId = emp.DeviceId, DeviceTimeUtc = DateTime.UtcNow, Signals = new DeviceSignals() }))
            .Read<DeviceHeartbeatResponse>();
        Assert.Equal(after.AccessVersion, hb.AccessVersion);

        // Stale editor (optimistic concurrency) ⇒ 409
        var stale = await admin.Http.PutAsJsonAsync($"api/v1/access/users/{emp.EmployeeId}", new UpdateUserAccessRequest
        {
            Overrides = Array.Empty<PermissionOverrideInput>(), Reason = "undo", ExpectedAccessVersion = view.AccessVersion
        }, ApiFixture.Json);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        // A change made by another process (portal / SQL) is picked up when the cache window ends (evicted here to keep the test fast).
        await f.ExecAsync("DELETE FROM dbo.AppUserPermissionOverride WHERE EmployeeID = @id; EXEC dbo.usp_AppAccess_Touch @EmployeeID = @id;", new { id = emp.EmployeeId });
        f.EvictAccess(emp.EmployeeId);
        Assert.Equal(HttpStatusCode.OK, (await emp.Http.GetAsync("api/v1/attendance/mine")).StatusCode);

        // Permission audit: old/new sets, by, when, reason, IP
        var audit = await (await admin.Http.GetAsync($"api/v1/access/audit?employeeId={emp.EmployeeId}")).Read<List<AccessAuditEntryDto>>();
        var entry = Assert.Single(audit);
        Assert.Equal("Attendance moved to biometric terminal", entry.Reason);
        Assert.Equal(admin.EmployeeId, entry.ActorEmployeeId);
        Assert.Contains(Permissions.AttendanceMark, entry.Details);
        Assert.True(entry.AtUtc > DateTime.UtcNow.AddMinutes(-5)); // (TestServer has no remote IP; IpAddress is stored when present)
    }

    [Fact]
    public async Task H01_rules_are_enforced_for_access_management()
    {
        var admin = await f.NewSessionAsync(Roles.Admin, prefix: "ADM");
        var super = await f.NewSessionAsync(Roles.SuperAdmin, prefix: "SA");
        var emp = await f.NewSessionAsync(prefix: "HE");
        var supervisor = await f.NewSessionAsync(Roles.Supervisor, prefix: "SUP");
        const string reason = "integration test";

        async Task<HttpResponseMessage> Put(Session by, int target, UpdateUserAccessRequest r) =>
            await by.Http.PutAsJsonAsync($"api/v1/access/users/{target}", r, ApiFixture.Json);

        // no access.manage
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(supervisor, emp.EmployeeId, new UpdateUserAccessRequest { SetDataScope = true, Reason = reason })).StatusCode);
        // only SuperAdmin touches SuperAdmin
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(admin, super.EmployeeId, new UpdateUserAccessRequest { SetDataScope = true, Reason = reason })).StatusCode);
        // cannot grant what the grantor does not hold (Admin has no role.manage)
        var grant = await Put(admin, emp.EmployeeId, new UpdateUserAccessRequest
        { Overrides = new[] { new PermissionOverrideInput { PermissionCode = Permissions.RoleManage, Effect = PermissionEffects.Grant } }, Reason = reason });
        Assert.Equal(HttpStatusCode.Forbidden, grant.StatusCode);
        Assert.Contains("role.manage", await grant.Content.ReadAsStringAsync());
        // cannot deny access.manage to oneself
        Assert.Equal(HttpStatusCode.Forbidden, (await Put(admin, admin.EmployeeId, new UpdateUserAccessRequest
        { Overrides = new[] { new PermissionOverrideInput { PermissionCode = Permissions.AccessManage, Effect = PermissionEffects.Deny } }, Reason = reason })).StatusCode);
        // reason is mandatory
        Assert.Equal(HttpStatusCode.BadRequest, (await Put(admin, emp.EmployeeId, new UpdateUserAccessRequest { SetDataScope = true, Reason = "" })).StatusCode);
        // a grant the admin holds is fine and raises nothing sensitive
        var ok = await Put(admin, emp.EmployeeId, new UpdateUserAccessRequest
        {
            Overrides = new[] { new PermissionOverrideInput { PermissionCode = Permissions.LeaveViewTeam, Effect = PermissionEffects.Grant, ExpiresUtc = DateTime.UtcNow.AddDays(7) } },
            Reason = reason
        });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Contains(Permissions.LeaveViewTeam, (await ok.Read<UpdateUserAccessResult>()).EffectivePermissions);
        // every refusal was audited as Denied
        Assert.True(await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppAuditEvent WHERE ModuleName = 'Access' AND EventResult = 'Denied' AND EmployeeID IN (@a, @s)",
            new { a = admin.EmployeeId, s = supervisor.EmployeeId }) >= 4);
    }

    [Fact]
    public async Task Role_permission_change_applies_to_holders_immediately_and_is_audited()
    {
        var super = await f.NewSessionAsync(Roles.SuperAdmin, prefix: "SA");
        var role = "Custom" + f.NextCode("R");
        var roleId = await f.CreateRoleAsync(role, "self", Permissions.MobileUse, Permissions.AttendanceMark, Permissions.AttendanceHistory, Permissions.BroadcastView);
        var holder = await f.NewSessionAsync(role, prefix: "RH");
        Assert.Equal(HttpStatusCode.OK, (await holder.Http.GetAsync("api/v1/attendance/mine")).StatusCode);

        var put = await super.Http.PutAsJsonAsync($"api/v1/access/roles/{roleId}/permissions", new UpdateRolePermissionsRequest
        {
            Permissions = new[] { Permissions.MobileUse, Permissions.BroadcastView }, Reason = "Attendance no longer used by this role"
        }, ApiFixture.Json);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await holder.Http.GetAsync("api/v1/attendance/mine")).StatusCode);
        Assert.Equal(1, await f.ScalarAsync<int>("""
            SELECT COUNT(*) FROM dbo.AppAuditEvent WHERE ModuleName = 'Access' AND ActionName = 'RolePermissionsChanged' AND EntityID = @id
              AND OldValueJson LIKE '%attendance.mark%' AND NewValueJson NOT LIKE '%attendance.mark%' AND AdditionalMetadata LIKE '%no longer used%'
            """, new { id = roleId.ToString() }));
        var roles = await (await super.Http.GetAsync("api/v1/access/roles")).Read<AccessRolesResponse>();
        Assert.Equal(PermissionRegistry.All.Count, roles.Catalogue.Count);
    }

    [Fact]
    public async Task Device_audit_events_are_idempotent_redacted_and_the_audit_chain_verifies()
    {
        var s = await f.NewSessionAsync(prefix: "AE");
        var other = await f.NewSessionAsync(prefix: "AO");
        var e1 = new AuditEventDto
        {
            EventId = Guid.NewGuid(), ModuleName = "Attendance", ActionName = "SelfieCaptured", DeviceEventTimeUtc = DateTime.UtcNow.AddHours(-3), OfflineEventFlag = true,
            AdditionalMetadata = "{\"password\":\"Secret#123\",\"step\":\"camera\"}", Latitude = 28.6, Longitude = 77.2, AccuracyMeters = 8
        };
        var e2 = new AuditEventDto { EventId = Guid.NewGuid(), ModuleName = "Sync", ActionName = "OfflineUnlock", DeviceEventTimeUtc = DateTime.UtcNow.AddMinutes(-1) };
        var bad = new AuditEventDto { EventId = Guid.NewGuid(), ModuleName = "Access", ActionName = "x", EventCategory = AuditEventCategory.Admin, DeviceEventTimeUtc = DateTime.UtcNow };
        var first = await (await s.Http.PostJson("api/v1/security/audit-events", new AuditEventsRequest { Events = new[] { e1, e2, bad } })).Read<EventIngestResponse>();
        Assert.Equal(2, first.Accepted);
        Assert.Equal(1, first.Rejected);
        var again = await (await s.Http.PostJson("api/v1/security/audit-events", new AuditEventsRequest { Events = new[] { e1, e2 } })).Read<EventIngestResponse>();
        Assert.Equal(2, again.Duplicates);
        var stolen = await (await other.Http.PostJson("api/v1/security/audit-events", new AuditEventsRequest { Events = new[] { e1 } })).Read<EventIngestResponse>();
        Assert.Equal(IngestOutcomes.Rejected, Assert.Single(stolen.Items).Outcome);

        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppAuditEvent WHERE EventUUID = @id AND OfflineEventFlag = 1 AND DeviceEventTimeUtc IS NOT NULL AND EmployeeID = @e",
            new { id = e1.EventId, e = s.EmployeeId }));
        var meta = await f.ScalarAsync<string>("SELECT AdditionalMetadata FROM dbo.AppAuditEvent WHERE EventUUID = @id", new { id = e1.EventId });
        Assert.DoesNotContain("Secret#123", meta);
        Assert.Contains("camera", meta);

        await using var cn = await f.OpenAsync();
        var verify = await Dapper.SqlMapper.QuerySingleAsync<(bool IsValid, long RowsChecked)>(cn, "dbo.usp_AppAuditEvent_Verify", commandType: System.Data.CommandType.StoredProcedure);
        Assert.True(verify.IsValid);
        Assert.True(verify.RowsChecked > 0);
    }

    [Fact]
    public async Task Device_events_are_idempotent_per_item_and_a_suspicious_jump_raises_an_alert()
    {
        var s = await f.NewSessionAsync(prefix: "DE");
        var conn = new ConnectivityEventDto { EventId = Guid.NewGuid(), EventType = ConnectivityEventTypes.MobileDataLost, DeviceTimeUtc = DateTime.UtcNow.AddMinutes(-20), NetworkType = "none" };
        var gpsEv = new GpsIntegrityEventDto { EventId = Guid.NewGuid(), EventType = GpsIntegrityEventTypes.LocationServiceOff, Cause = GpsIntegrityCause.DeviceSetting, DeviceTimeUtc = DateTime.UtcNow.AddMinutes(-10) };
        var dev = new DeviceSecurityEventDto { EventId = Guid.NewGuid(), EventType = DeviceSecurityEventTypes.DeveloperOptionsOn, DeviceTimeUtc = DateTime.UtcNow.AddMinutes(-5) };
        var invalid = new ConnectivityEventDto { EventId = Guid.NewGuid(), EventType = "DataSwitchedOff", DeviceTimeUtc = DateTime.UtcNow };
        var req = new DeviceEventsRequest { Connectivity = new[] { conn, invalid }, GpsIntegrity = new[] { gpsEv }, Device = new[] { dev } };
        var r1 = await (await s.Http.PostJson("api/v1/security/device-events", req)).Read<EventIngestResponse>();
        Assert.Equal(3, r1.Accepted);
        Assert.Equal(IngestOutcomes.Rejected, r1.Items.Single(i => i.EventId == invalid.EventId).Outcome);
        var r2 = await (await s.Http.PostJson("api/v1/security/device-events", req with { Connectivity = new[] { conn } })).Read<EventIngestResponse>();
        Assert.Equal(3, r2.Duplicates);
        Assert.Equal(0, r2.Accepted);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppConnectivityEvent WHERE EventID = @id", new { id = conn.EventId }));

        // Impossible speed (50 km in 60 s, good accuracy) ⇒ server-derived Source 'S' events + SuspiciousLocationJump alert (risk indicator, not proof)
        var duty = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.OK, (await s.Http.PostJson("api/v1/duty/start", new DutyStartRequest { DutySessionId = duty, DeviceStartTimeUtc = DateTime.UtcNow.AddMinutes(-10), Location = TestData.Fix(), TrackingIntervalSeconds = 60 })).StatusCode);
        var t0 = DateTime.UtcNow.AddMinutes(-5);
        var p1 = new GpsPointDto { GpsEventId = Guid.NewGuid(), DutySessionId = duty, Latitude = 28.6139, Longitude = 77.2090, AccuracyMeters = 8, DeviceCaptureTimeUtc = t0, FixTimeUtc = t0 };
        var p2 = new GpsPointDto { GpsEventId = Guid.NewGuid(), DutySessionId = duty, Latitude = 29.0600, Longitude = 77.2090, AccuracyMeters = 8, DeviceCaptureTimeUtc = t0.AddSeconds(60), FixTimeUtc = t0.AddSeconds(60) };
        var batch = new GpsBatchRequest { BatchId = Guid.NewGuid(), Points = new[] { p1, p2 } };
        Assert.Equal(HttpStatusCode.OK, (await s.Http.PostJson("api/v1/tracking/gps-batch", batch)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await s.Http.PostJson("api/v1/tracking/gps-batch", batch)).StatusCode); // re-sent batch: no duplicate S events
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppGPSIntegrityEvent WHERE EmployeeID = @e AND Source = 'S' AND EventType = 'ImpossibleSpeed'", new { e = s.EmployeeId }));
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppAlert WHERE EmployeeID = @e AND AlertType = 22 AND Details LIKE 'Suspected manipulation%'", new { e = s.EmployeeId }));
    }

    [Fact]
    public async Task Worker_raises_connectivity_gap_and_gps_gap_alerts_and_security_alerts_are_scoped()
    {
        var role = "SecTeam" + f.NextCode("R");
        await f.CreateRoleAsync(role, "team", Permissions.MobileUse, Permissions.SecurityAlerts, Permissions.DutyStart);
        var manager = await f.NewSessionAsync(role, prefix: "SM");
        var silent = await f.NewSessionAsync(managerId: manager.EmployeeId, prefix: "SG");
        var stale = await f.NewSessionAsync(managerId: manager.EmployeeId, prefix: "ST");
        var outsider = await f.NewSessionAsync(prefix: "SX");
        var admin = await f.NewSessionAsync(Roles.Admin, prefix: "ADM");

        foreach (var s in new[] { silent, stale, outsider })
            Assert.Equal(HttpStatusCode.OK, (await s.Http.PostJson("api/v1/duty/start", new DutyStartRequest
            { DutySessionId = Guid.NewGuid(), DeviceStartTimeUtc = DateTime.UtcNow.AddMinutes(-90), Location = TestData.Fix(), TrackingIntervalSeconds = 60 })).StatusCode);
        // "stale": in contact, but the newest stored fix is 40 min old
        await stale.Http.PostJson("api/v1/tracking/gps-batch", new GpsBatchRequest
        {
            BatchId = Guid.NewGuid(), Points = new[] { new GpsPointDto { GpsEventId = Guid.NewGuid(), Latitude = 28.61, Longitude = 77.20, AccuracyMeters = 10, DeviceCaptureTimeUtc = DateTime.UtcNow.AddMinutes(-40) } }
        });
        // "silent" and "outsider": no request from the phone for 2 hours (server-observed)
        foreach (var s in new[] { silent, outsider })
            await f.ExecAsync("""
                UPDATE dbo.AppDeviceRegistration SET LastSeenUtc = DATEADD(HOUR, -2, SYSUTCDATETIME()), LastHeartbeatUtc = DATEADD(HOUR, -2, SYSUTCDATETIME()) WHERE EmployeeID = @e;
                UPDATE dbo.AppEmployeeLastLocation SET LastServerContactUtc = DATEADD(HOUR, -2, SYSUTCDATETIME()) WHERE EmployeeID = @e;
                """, new { e = s.EmployeeId });
        await f.ExecAsync("UPDATE dbo.AppEmployeeLastLocation SET LastServerContactUtc = SYSUTCDATETIME() WHERE EmployeeID = @e", new { e = stale.EmployeeId });
        await f.ExecAsync("UPDATE dbo.AppDeviceRegistration SET LastSeenUtc = SYSUTCDATETIME() WHERE EmployeeID = @e", new { e = stale.EmployeeId });

        var monitoring = f.Factory.Services.GetRequiredService<MonitoringService>();
        await monitoring.TrackingAsync(CancellationToken.None);
        await monitoring.TrackingAsync(CancellationToken.None);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppAlert WHERE EmployeeID = @e AND AlertType = 19 AND Details LIKE 'Server-observed communication gap%' AND Title = @t",
            new { e = silent.EmployeeId, t = ConnectivityEventTypes.LossDisplayText }));
        Assert.Equal(0, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppAlert WHERE EmployeeID = @e AND AlertType = 2", new { e = silent.EmployeeId })); // no double alert
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppAlert WHERE EmployeeID = @e AND AlertType = 20", new { e = stale.EmployeeId }));
        Assert.Equal(0, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppAlert WHERE EmployeeID = @e AND AlertType = 1", new { e = stale.EmployeeId }));
        Assert.True(await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppNotification WHERE EmployeeID = @m AND Category = 'Security'", new { m = manager.EmployeeId }) >= 1);
        await f.ExecAsync("""
            EXEC dbo.usp_AppAlert_Raise @AlertType = 24, @Severity = 2, @DedupKey = @key, @Title = N'About the manager', @EmployeeID = @m
            """, new { key = "test:self:" + manager.EmployeeId, m = manager.EmployeeId });

        // Scoped list: the team manager sees the team's alerts only, never the outsider's or his own
        var mine = await (await manager.Http.GetAsync("api/v1/security/alerts")).Read<List<SecurityAlertDto>>();
        Assert.Contains(mine, a => a.EmployeeId == silent.EmployeeId && a.AlertType == AlertType.ConnectivityGap);
        Assert.DoesNotContain(mine, a => a.EmployeeId == outsider.EmployeeId);
        Assert.DoesNotContain(mine, a => a.EmployeeId == manager.EmployeeId);
        var all = await (await admin.Http.GetAsync("api/v1/security/alerts")).Read<List<SecurityAlertDto>>();
        Assert.Contains(all, a => a.EmployeeId == outsider.EmployeeId);
        Assert.Equal(HttpStatusCode.Forbidden, (await silent.Http.GetAsync("api/v1/security/alerts")).StatusCode);

        var teamAlert = mine.First(a => a.EmployeeId == silent.EmployeeId);
        var outsiderAlert = all.First(a => a.EmployeeId == outsider.EmployeeId);
        var selfAlert = await f.ScalarAsync<long>("SELECT AlertID FROM dbo.AppAlert WHERE EmployeeID = @m AND AlertType = 24", new { m = manager.EmployeeId });
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.Http.PostJson($"api/v1/security/alerts/{teamAlert.AlertId}/resolve", new ResolveAlertRequest { Remarks = "" })).StatusCode);
        var resolved = await manager.Http.PostJson($"api/v1/security/alerts/{teamAlert.AlertId}/resolve", new ResolveAlertRequest { Remarks = "Phone was in a basement, confirmed by call" });
        Assert.Equal(HttpStatusCode.OK, resolved.StatusCode);
        Assert.Equal(AlertStatus.Resolved, (await resolved.Read<SecurityAlertDto>()).Status);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppAlertResolution WHERE AlertID = @a AND ToStatus = 3 AND ByEmployeeID = @m", new { a = teamAlert.AlertId, m = manager.EmployeeId }));
        Assert.Equal(HttpStatusCode.NotFound, (await manager.Http.PostJson($"api/v1/security/alerts/{outsiderAlert.AlertId}/resolve", new ResolveAlertRequest { Remarks = "not mine" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.Http.PostJson($"api/v1/security/alerts/{selfAlert}/resolve", new ResolveAlertRequest { Remarks = "about me" })).StatusCode);
    }

    [Fact]
    public async Task New_mobile_visible_settings_flow_through_the_settings_api()
    {
        var s = await f.NewSessionAsync(prefix: "ST");
        var settings = await (await s.Http.GetAsync("api/v1/settings")).Read<SettingsResponse>();
        foreach (var key in SettingKeys.EnterpriseMobileVisible) Assert.True(settings.Values.ContainsKey(key), key);
        Assert.False(settings.Values.ContainsKey(SettingKeys.LeaveApprovalLevels));
        Assert.False(settings.Values.ContainsKey(SettingKeys.SalarySlipMaxVerificationAttempts));
        Assert.False(settings.Values.ContainsKey(SettingKeys.TrackingAlertRecipients));
    }
}
