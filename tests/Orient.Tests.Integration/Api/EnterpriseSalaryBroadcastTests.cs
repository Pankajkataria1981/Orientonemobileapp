using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Access;
using Orient.Infrastructure.Operations;
using Orient.Infrastructure.SalarySlips;

namespace Orient.Tests.Integration.Api;

/// <summary>Salary slips (M3) and broadcasts (M4) on the real SQL 2014 database.</summary>
[Collection(ApiCollection.Name)]
public sealed class EnterpriseSalaryBroadcastTests(ApiFixture f)
{
    private static readonly TimeZoneInfo Ist = TimeZoneInfo.FindSystemTimeZoneById("India Standard Time");

    private static byte[] Pdf(string marker) => Encoding.ASCII.GetBytes($"%PDF-1.4\n1 0 obj << /Type /Catalog >> endobj\n% {marker}\ntrailer << /Root 1 0 R >>\n%%EOF\n");

    private async Task SetHrDataAsync(int employeeId, string card, DateTime dob, DateTime doj) =>
        await f.ExecAsync("UPDATE dbo.AppEmployee SET CardNumber = @card, DateOfBirthLocal = @dob, DateOfJoiningLocal = @doj WHERE EmployeeID = @employeeId",
            new { employeeId, card, dob, doj });

    private async Task<SalarySlipImportResult> ImportAsync(int hrEmployeeId, params (string Name, byte[] Bytes)[] files)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, bytes) in files)
            {
                await using var s = zip.CreateEntry(name).Open();
                await s.WriteAsync(bytes);
            }
        ms.Position = 0;
        using var scope = f.Factory.Services.CreateScope();
        var actor = await scope.ServiceProvider.GetRequiredService<ActorFactory>().ForPortalAsync(hrEmployeeId, "HR", null, "127.0.0.1", "integration", "it");
        return await scope.ServiceProvider.GetRequiredService<SalarySlipImportService>().ImportZipAsync(actor, ms, "zip upload (test)", CancellationToken.None);
    }

    [Fact]
    public async Task Card_number_of_another_employee_is_rejected_generically_without_values_in_audit_and_locks_out()
    {
        var a = await f.NewSessionAsync(prefix: "SA");
        var b = await f.NewSessionAsync(prefix: "SB");
        var cardA = "CA" + f.NextCode("X");
        var cardB = "CB" + f.NextCode("X");
        await SetHrDataAsync(a.EmployeeId, cardA, new DateTime(1990, 5, 17), new DateTime(2015, 4, 1));
        await SetHrDataAsync(b.EmployeeId, cardB, new DateTime(1988, 1, 2), new DateTime(2012, 7, 9));

        var wrong = new SalarySlipVerifyRequest { CardNumber = cardB, DateOfBirth = new DateTime(1990, 5, 17), DateOfJoining = new DateTime(2015, 4, 1) };
        SalarySlipVerifyResponse last = new();
        for (var i = 0; i < 5; i++)
        {
            last = await (await a.Http.PostJson("api/v1/salary-slips/verify", wrong)).Read<SalarySlipVerifyResponse>();
            Assert.False(last.Verified);
            Assert.Null(last.Grant);
            Assert.Equal(SalarySlipService.GenericFailureMessage, last.Message);
        }
        Assert.NotNull(last.LockedUntilUtc);
        // locked: even the correct details are refused now (same generic answer)
        var locked = await (await a.Http.PostJson("api/v1/salary-slips/verify", wrong with { CardNumber = cardA })).Read<SalarySlipVerifyResponse>();
        Assert.False(locked.Verified);
        Assert.NotNull(locked.LockedUntilUtc);

        Assert.Equal(5, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppSalarySlipVerificationAudit WHERE EmployeeID = @e AND FailureReason = 'CardMismatch'", new { e = a.EmployeeId }));
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppSalarySlipVerificationAudit WHERE EmployeeID = @e AND Result = 'Locked'", new { e = a.EmployeeId }));
        Assert.Equal(0, await f.ScalarAsync<int>("""
            SELECT COUNT(*) FROM dbo.AppAuditEvent
            WHERE ISNULL(OldValueJson, '') + ISNULL(NewValueJson, '') + ISNULL(AdditionalMetadata, '') + ISNULL(EntityID, '') LIKE @card
               OR ISNULL(OldValueJson, '') + ISNULL(NewValueJson, '') + ISNULL(AdditionalMetadata, '') LIKE '%1990-05-17%'
            """, new { card = "%" + cardB + "%" }));
        Assert.True(await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppAuditEvent WHERE EmployeeID = @e AND ModuleName = 'SalarySlip' AND ActionName = 'VerificationFailure'",
            new { e = a.EmployeeId }) == 5);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppAlert WHERE EmployeeID = @e AND AlertType = 23", new { e = a.EmployeeId }));
    }

    [Fact]
    public async Task Own_pdf_downloads_with_matching_hash_other_pdf_is_404_with_denied_audit_and_a_damaged_file_is_409()
    {
        var hr = await f.NewSessionAsync(Roles.HRManager, prefix: "HR");
        var a = await f.NewSessionAsync(prefix: "PA");
        var b = await f.NewSessionAsync(prefix: "PB");
        var cardA = "PA" + f.NextCode("X");
        var cardB = "PB" + f.NextCode("X");
        await SetHrDataAsync(a.EmployeeId, cardA, new DateTime(1991, 3, 3), new DateTime(2018, 1, 15));
        await SetHrDataAsync(b.EmployeeId, cardB, new DateTime(1992, 4, 4), new DateTime(2019, 2, 16));
        var month = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Ist).Date.AddMonths(-1);
        var period = $"{month:yyyy}-{month:MM}";
        var pdfA = Pdf("A " + Guid.NewGuid());
        var pdfB = Pdf("B " + Guid.NewGuid());

        var import = await ImportAsync(hr.EmployeeId,
            ($"{cardA}_{period}.pdf", pdfA), ($"{cardB}_{month:yyyyMM}.pdf", pdfB), ($"{cardA}_{period}.pdf".Replace(".pdf", "-copy.pdf"), pdfA),
            ($"UNKNOWN{f.NextCode("C")}_{period}.pdf", Pdf("u " + Guid.NewGuid())), ("readme.txt", Encoding.ASCII.GetBytes("hello")),
            ($"{cardB}_{period}.pdf".Replace(cardB, cardB + "Z"), Pdf("z " + Guid.NewGuid())), ($"{cardA}_2001-01.pdf", Encoding.ASCII.GetBytes("not a pdf")));
        Assert.Equal(2, import.Imported);
        Assert.Contains(import.Items, i => i.Outcome == SalarySlipImportOutcomes.UnmappedCard);
        Assert.Contains(import.Items, i => i.Outcome == SalarySlipImportOutcomes.BadName);
        Assert.Contains(import.Items, i => i.Outcome == SalarySlipImportOutcomes.InvalidPdf);
        Assert.Equal(import.Items.Count, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppSalarySlipImportItem WHERE BatchID = @id", new { id = import.BatchId }));
        var duplicate = await ImportAsync(hr.EmployeeId, ($"{cardA}_{period}.pdf", pdfA));
        Assert.Equal(SalarySlipImportOutcomes.DuplicateFile, Assert.Single(duplicate.Items).Outcome);
        var slipA = await f.ScalarAsync<int>("SELECT SalarySlipID FROM dbo.AppSalarySlip WHERE EmployeeID = @e", new { e = a.EmployeeId });
        var slipB = await f.ScalarAsync<int>("SELECT SalarySlipID FROM dbo.AppSalarySlip WHERE EmployeeID = @e", new { e = b.EmployeeId });

        // no grant ⇒ verification required
        var noGrant = await a.Http.GetAsync("api/v1/salary-slips");
        Assert.Equal(HttpStatusCode.Forbidden, noGrant.StatusCode);
        Assert.Equal(SalarySlipErrorCodes.VerificationRequired, await noGrant.CodeAsync());

        var verified = await (await a.Http.PostJson("api/v1/salary-slips/verify", new SalarySlipVerifyRequest
        { CardNumber = cardA.ToLowerInvariant(), DateOfBirth = new DateTime(1991, 3, 3), DateOfJoining = new DateTime(2018, 1, 15) })).Read<SalarySlipVerifyResponse>();
        Assert.True(verified.Verified);
        Assert.Equal(43, verified.Grant!.Length); // 256-bit base64url
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppSalarySlipAccessGrant WHERE EmployeeID = @e AND DeviceID = @d AND TokenHash = @h",
            new { e = a.EmployeeId, d = a.DeviceId, h = SalarySlipService.HashGrant(verified.Grant) }));
        a.Http.DefaultRequestHeaders.Add(ApiRoutes.SalarySlips.GrantHeader, verified.Grant);

        var list = await a.Http.GetAsync("api/v1/salary-slips");
        Assert.Equal("no-store", list.Headers.CacheControl?.ToString());
        var item = Assert.Single((await list.Read<SalarySlipListResponse>()).Items);
        Assert.Equal(slipA, item.SalarySlipId);

        var pdf = await a.Http.GetAsync($"api/v1/salary-slips/{slipA}/pdf?disposition=inline");
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
        Assert.True(pdf.Headers.CacheControl?.NoStore);
        var bytes = await pdf.Content.ReadAsByteArrayAsync();
        Assert.Equal(Convert.ToHexString(SHA256.HashData(pdfA)), Convert.ToHexString(SHA256.HashData(bytes)));
        Assert.Equal(HttpStatusCode.OK, (await a.Http.GetAsync($"api/v1/salary-slips/{slipA}/pdf?disposition=attachment")).StatusCode);

        // grant is bound to the device/session: another session of another employee cannot use it, and B's slip is 404 for A
        var other = await a.Http.GetAsync($"api/v1/salary-slips/{slipB}/pdf");
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppSalarySlipAccessAudit WHERE EmployeeID = @e AND RequestedSlipID = @s AND Result = 'Denied' AND SalarySlipID IS NULL",
            new { e = a.EmployeeId, s = slipB }));
        Assert.True(await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppAuditEvent WHERE EmployeeID = @e AND ActionName = 'PdfDenied' AND EventResult = 'Denied'", new { e = a.EmployeeId }) >= 1);
        b.Http.DefaultRequestHeaders.Add(ApiRoutes.SalarySlips.GrantHeader, verified.Grant);
        Assert.Equal(HttpStatusCode.Forbidden, (await b.Http.GetAsync("api/v1/salary-slips")).StatusCode);

        // damaged file ⇒ 409 + status Damaged
        var reference = await f.ScalarAsync<string>("SELECT v.FileReference FROM dbo.AppSalarySlipFileVersion AS v JOIN dbo.AppSalarySlip AS s ON s.CurrentVersionID = v.VersionID WHERE s.SalarySlipID = @id", new { id = slipA });
        await File.WriteAllBytesAsync(Path.Combine(f.EvidenceRoot, "salary-slips", reference.Replace('/', Path.DirectorySeparatorChar)), Pdf("tampered"));
        var damaged = await a.Http.GetAsync($"api/v1/salary-slips/{slipA}/pdf");
        Assert.Equal(HttpStatusCode.Conflict, damaged.StatusCode);
        Assert.Equal(SalarySlipErrorCodes.FileDamaged, await damaged.CodeAsync());
        Assert.Equal(3, await f.ScalarAsync<int>("SELECT FileStatus FROM dbo.AppSalarySlip WHERE SalarySlipID = @id", new { id = slipA }));

        // re-import of the month ⇒ new version (old kept), slip available again
        var replaced = await ImportAsync(hr.EmployeeId, ($"{cardA}_{period}.pdf", Pdf("A2 " + Guid.NewGuid())));
        Assert.Equal(SalarySlipImportOutcomes.Replaced, Assert.Single(replaced.Items).Outcome);
        Assert.Equal(2, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppSalarySlipFileVersion WHERE SalarySlipID = @id", new { id = slipA }));
        Assert.Equal(HttpStatusCode.OK, (await a.Http.GetAsync($"api/v1/salary-slips/{slipA}/pdf")).StatusCode);

        using var scope = f.Factory.Services.CreateScope();
        var actor = await scope.ServiceProvider.GetRequiredService<ActorFactory>().ForPortalAsync(hr.EmployeeId, hr.Code, null, null, null, null);
        var missing = await scope.ServiceProvider.GetRequiredService<SalarySlipImportService>().MissingAsync(actor, month.AddMonths(-1).Year, month.AddMonths(-1).Month, null, CancellationToken.None);
        Assert.Contains(missing, m => m.EmployeeId == a.EmployeeId);
    }

    // ------------------------------------------------------------------ broadcasts
    private static BroadcastCreateRequest Message(string kind, params int[] ids) => new()
    {
        BroadcastId = Guid.NewGuid(), Title = "Safety briefing", Body = "Wear helmets on site.", CategoryId = 1, Priority = BroadcastPriority.Important,
        RequireAck = true, Targets = new[] { new BroadcastTargetDto { Kind = kind, Ids = ids } }, DeviceCreatedUtc = DateTime.UtcNow
    };

    [Fact]
    public async Task Super_admin_broadcast_to_all_reaches_every_active_employee()
    {
        var super = await f.NewSessionAsync(Roles.SuperAdmin, prefix: "BS");
        var emp = await f.NewSessionAsync(prefix: "BE");
        var msg = Message(BroadcastTargetKinds.All);
        var created = await (await super.Http.PostJson("api/v1/broadcasts", msg)).Read<BroadcastCreateResult>();
        var active = await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppEmployee WHERE IsActive = 1 AND EmployeeID <> @me", new { me = super.EmployeeId });
        Assert.Equal(BroadcastStatus.Sent, created.Status);
        Assert.Equal(active, created.ResolvedRecipientCount);
        Assert.True((await (await super.Http.PostJson("api/v1/broadcasts", msg)).Read<BroadcastCreateResult>()).AlreadyExisted);
        var inbox = await (await emp.Http.GetAsync("api/v1/broadcasts/inbox")).Read<BroadcastInboxResponse>();
        Assert.Contains(inbox.Items, i => i.BroadcastId == msg.BroadcastId && i.RequireAck);
    }

    [Fact]
    public async Task Manager_broadcast_outside_team_is_403_inside_reaches_only_the_team_and_inbox_read_ack_are_idempotent()
    {
        var dept = await f.CreateDepartmentAsync(f.NextCode("BD"));
        var manager = await f.NewSessionAsync(Roles.Supervisor, dept, prefix: "BM");
        var e1 = await f.NewSessionAsync(Roles.Employee, dept, manager.EmployeeId, prefix: "B1");
        var e2 = await f.NewSessionAsync(Roles.Employee, dept, manager.EmployeeId, prefix: "B2");
        var outsider = await f.NewSessionAsync(Roles.Employee, dept, prefix: "BX");

        var meta = await (await manager.Http.GetAsync("api/v1/broadcasts/meta")).Read<BroadcastMetaResponse>();
        Assert.Equal(new[] { e1.EmployeeId, e2.EmployeeId }.OrderBy(x => x), meta.Employees.Select(x => x.Id).OrderBy(x => x));
        Assert.False(meta.CanSchedule);

        foreach (var bad in new[] { Message(BroadcastTargetKinds.Employees, outsider.EmployeeId), Message(BroadcastTargetKinds.Employees, e1.EmployeeId, outsider.EmployeeId),
                                    Message(BroadcastTargetKinds.Departments, dept), Message(BroadcastTargetKinds.All) })
        {
            var r = await manager.Http.PostJson("api/v1/broadcasts", bad);
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
            Assert.Equal(0, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppBroadcastMaster WHERE BroadcastID = @id", new { id = bad.BroadcastId }));
        }
        var scheduled = Message(BroadcastTargetKinds.Employees, e1.EmployeeId) with { ScheduledUtc = DateTime.UtcNow.AddHours(2) };
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.Http.PostJson("api/v1/broadcasts", scheduled)).StatusCode); // no broadcast.schedule

        var msg = Message(BroadcastTargetKinds.Employees, e1.EmployeeId, e2.EmployeeId);
        var created = await (await manager.Http.PostJson("api/v1/broadcasts", msg)).Read<BroadcastCreateResult>();
        Assert.Equal(2, created.ResolvedRecipientCount);
        Assert.Equal(new[] { e1.EmployeeId, e2.EmployeeId }.OrderBy(x => x),
            (await (await f.OpenAsync()).QueryIdsAsync("SELECT EmployeeID FROM dbo.AppBroadcastRecipient WHERE BroadcastID = @id ORDER BY EmployeeID", msg.BroadcastId)));
        Assert.DoesNotContain((await (await outsider.Http.GetAsync("api/v1/broadcasts/inbox")).Read<BroadcastInboxResponse>()).Items, i => i.BroadcastId == msg.BroadcastId);

        // inbox marks DeliveredToApp once; read / ack idempotent; a delayed (offline) ack keeps its device time
        for (var i = 0; i < 2; i++) Assert.Contains((await (await e1.Http.GetAsync("api/v1/broadcasts/inbox")).Read<BroadcastInboxResponse>()).Items, x => x.BroadcastId == msg.BroadcastId);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppBroadcastDelivery WHERE BroadcastID = @id AND EmployeeID = @e AND Status = 4", new { id = msg.BroadcastId, e = e1.EmployeeId }));
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.NoContent, (await e1.Http.PostJson($"api/v1/broadcasts/{msg.BroadcastId}/read", new BroadcastReadRequest { ReadUtc = DateTime.UtcNow.AddMinutes(-1) })).StatusCode);
        var delayed = DateTime.UtcNow.AddDays(-3);
        var ack = new BroadcastAckRequest { AckId = Guid.NewGuid(), AckUtc = delayed };
        for (var i = 0; i < 2; i++) Assert.Equal(HttpStatusCode.NoContent, (await e1.Http.PostJson($"api/v1/broadcasts/{msg.BroadcastId}/ack", ack)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await e1.Http.PostJson($"api/v1/broadcasts/{msg.BroadcastId}/ack", ack with { AckId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await e2.Http.PostJson($"api/v1/broadcasts/{msg.BroadcastId}/ack", ack)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.Http.PostJson($"api/v1/broadcasts/{msg.BroadcastId}/ack", new BroadcastAckRequest { AckId = Guid.NewGuid(), AckUtc = DateTime.UtcNow })).StatusCode);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppBroadcastReadReceipt WHERE BroadcastID = @id", new { id = msg.BroadcastId }));
        var storedAck = await f.ScalarAsync<DateTime>("SELECT AckUtc FROM dbo.AppBroadcastAcknowledgment WHERE BroadcastID = @id AND EmployeeID = @e", new { id = msg.BroadcastId, e = e1.EmployeeId });
        Assert.True(Math.Abs((storedAck - delayed).TotalSeconds) < 1);

        var report = await (await manager.Http.GetAsync($"api/v1/broadcasts/{msg.BroadcastId}/report")).Read<BroadcastReportResponse>();
        Assert.Equal(2, report.Broadcast.Counts.Recipients);
        Assert.Equal(1, report.Broadcast.Counts.Delivered);
        Assert.Equal(1, report.Broadcast.Counts.Read);
        Assert.Equal(1, report.Broadcast.Counts.Acknowledged);
        Assert.Equal(1, report.Broadcast.Counts.Pending);
        Assert.Equal(0, report.Broadcast.Counts.AcceptedByProvider); // no push provider configured: nothing is claimed as delivered
        Assert.Equal(HttpStatusCode.NotFound, (await (await f.NewSessionAsync(Roles.Supervisor, prefix: "BO")).Http.GetAsync($"api/v1/broadcasts/{msg.BroadcastId}/report")).StatusCode);
    }

    [Fact]
    public async Task Scheduled_broadcast_is_sent_by_the_worker_with_recipients_resolved_at_send_time()
    {
        var hr = await f.NewSessionAsync(Roles.HRManager, prefix: "BH");
        var emp = await f.NewSessionAsync(prefix: "BR");
        var msg = Message(BroadcastTargetKinds.Employees, emp.EmployeeId) with { ScheduledUtc = DateTime.UtcNow.AddHours(1) };
        var created = await (await hr.Http.PostJson("api/v1/broadcasts", msg)).Read<BroadcastCreateResult>();
        Assert.Equal(BroadcastStatus.Scheduled, created.Status);
        Assert.Equal(0, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppBroadcastRecipient WHERE BroadcastID = @id", new { id = msg.BroadcastId }));
        await f.ExecAsync("UPDATE dbo.AppBroadcastMaster SET ScheduledUtc = DATEADD(MINUTE, -1, SYSUTCDATETIME()) WHERE BroadcastID = @id", new { id = msg.BroadcastId });
        var dispatcher = f.Factory.Services.GetRequiredService<BroadcastDispatchService>();
        await dispatcher.RunOnceAsync(CancellationToken.None);
        Assert.Equal((int)BroadcastStatus.Sent, await f.ScalarAsync<int>("SELECT Status FROM dbo.AppBroadcastMaster WHERE BroadcastID = @id", new { id = msg.BroadcastId }));
        Assert.Contains((await (await emp.Http.GetAsync("api/v1/broadcasts/inbox")).Read<BroadcastInboxResponse>()).Items, i => i.BroadcastId == msg.BroadcastId);
    }
}

internal static class BroadcastTestSql
{
    public static async Task<IReadOnlyList<int>> QueryIdsAsync(this Microsoft.Data.SqlClient.SqlConnection cn, string sql, Guid id)
    {
        await using (cn)
            return (await Dapper.SqlMapper.QueryAsync<int>(cn, sql, new { id })).ToList();
    }
}
