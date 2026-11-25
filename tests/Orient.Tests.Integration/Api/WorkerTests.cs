using Microsoft.Extensions.DependencyInjection;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Operations;
using Orient.Infrastructure.Verification;

namespace Orient.Tests.Integration.Api;

[Collection(ApiCollection.Name)]
public sealed class WorkerTests(ApiFixture f)
{
    [Fact]
    public async Task Verification_worker_claims_and_finalises_queued_records()
    {
        var s = await f.NewSessionAsync();
        var att = TestData.Attendance();
        await s.Http.PostJson("api/v1/attendance", att);
        var processor = f.Factory.Services.GetRequiredService<VerificationProcessor>();
        for (var i = 0; i < 10 && await processor.RunOnceAsync(CancellationToken.None) > 0; i++) { }
        var status = await f.ScalarAsync<int>("SELECT VerificationStatus FROM dbo.AppAttendance WHERE AttendanceID = @id", new { id = att.AttendanceId });
        Assert.True(status is (int)VerificationStatus.Verified or (int)VerificationStatus.Flagged);
        // two evaluation passes are kept (receipt + final), the latest one is what the owner row summarises
        Assert.Equal(2, await f.ScalarAsync<int>("SELECT COUNT(DISTINCT EvaluatedUtc) FROM dbo.AppVerificationResult WHERE OwnerID = @id", new { id = att.AttendanceId }));
        Assert.Equal(status, await f.ScalarAsync<int>("SELECT VerificationStatus FROM dbo.AppActivityTimeline WHERE ReferenceID = @id", new { id = att.AttendanceId }));
    }

    [Fact]
    public async Task Monitoring_raises_deduplicated_alerts_and_auto_closes_expired_duty()
    {
        var s = await f.NewSessionAsync();
        var duty = new DutyStartRequest { DutySessionId = Guid.NewGuid(), DeviceStartTimeUtc = DateTime.UtcNow.AddMinutes(-5), Location = TestData.Fix(), TrackingIntervalSeconds = 300 };
        await s.Http.PostJson("api/v1/duty/start", duty);
        // make the session two days old so its duty window has certainly ended
        await f.ExecAsync("UPDATE dbo.AppDutySession SET DeviceStartTimeUtc = DATEADD(DAY, -2, DeviceStartTimeUtc), StartDateLocal = DATEADD(DAY, -2, StartDateLocal) WHERE DutySessionID = @id",
            new { id = duty.DutySessionId });
        var visit = Guid.NewGuid();
        await s.Http.PostJson("api/v1/visits", new VisitCreateRequest { VisitId = visit, VisitTypeId = 1, PartyName = "Open visit party", DeviceCreatedUtc = DateTime.UtcNow.AddHours(-13) });
        await s.Http.PostJson($"api/v1/visits/{visit}/check-in", new VisitCheckInRequest { VisitId = visit, DeviceCheckInUtc = DateTime.UtcNow.AddHours(-12), Location = TestData.Fix(at: DateTime.UtcNow.AddHours(-12)) });
        var ev = TestData.Evidence(EvidenceKind.AttendanceSelfie, TestData.Jpeg(4004));
        var att = TestData.Attendance(evidence: new[] { ev });
        await s.Http.PostJson("api/v1/attendance", att);
        await f.ExecAsync("UPDATE dbo.AppEvidence SET DeclaredUtc = DATEADD(HOUR, -12, DeclaredUtc) WHERE EvidenceID = @id", new { id = ev.EvidenceId });

        var monitoring = f.Factory.Services.GetRequiredService<MonitoringService>();
        Assert.True(await monitoring.AutoCloseDutyAsync(CancellationToken.None) >= 1);
        Assert.Equal(3, await f.ScalarAsync<int>("SELECT Status FROM dbo.AppDutySession WHERE DutySessionID = @id", new { id = duty.DutySessionId }));
        Assert.Equal("DutyWindowExpired", await f.ScalarAsync<string>("SELECT EndReason FROM dbo.AppDutySession WHERE DutySessionID = @id", new { id = duty.DutySessionId }));

        await monitoring.RunOnceAsync(CancellationToken.None);
        await monitoring.RunOnceAsync(CancellationToken.None);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppAlert WHERE AlertType = 7 AND ReferenceID = @visit", new { visit }));
        Assert.Equal(2, await f.ScalarAsync<int>("SELECT OccurrenceCount FROM dbo.AppAlert WHERE AlertType = 7 AND ReferenceID = @visit", new { visit }));
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppAlert WHERE AlertType = 14 AND ReferenceID = @id", new { id = att.AttendanceId }));
        foreach (var check in new Func<CancellationToken, Task<int>>[] { monitoring.TrackingAsync, monitoring.MissingAttendanceAsync, monitoring.MissedVisitsAsync, monitoring.SyncBacklogAsync })
            await check(CancellationToken.None);
    }

    [Fact]
    public async Task Retention_and_notification_jobs_run_against_sql_2014()
    {
        await f.Factory.Services.GetRequiredService<RetentionService>().RunAsync(CancellationToken.None);
        Assert.True(await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppRetentionRun") >= 4);
        Assert.Equal(0, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppRetentionRun WHERE Status = 'Failed'"));

        await f.ExecAsync("INSERT dbo.AppEmailOutbox (ToAddress, Subject, Body) VALUES (N'someone@example.invalid', N'Test', N'Body')");
        var notifications = f.Factory.Services.GetRequiredService<NotificationService>();
        await notifications.RunOnceAsync(CancellationToken.None); // SMTP not configured ⇒ outbox untouched
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppEmailOutbox WHERE Status = 0"));
    }
}
