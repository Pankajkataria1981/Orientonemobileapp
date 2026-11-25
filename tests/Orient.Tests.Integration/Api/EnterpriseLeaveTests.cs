using System.Net;
using System.Text.Json;
using Orient.Contracts;
using Orient.Domain;

namespace Orient.Tests.Integration.Api;

/// <summary>Leave (M2) server rules on the real SQL 2014 database.</summary>
[Collection(ApiCollection.Name)]
public sealed class EnterpriseLeaveTests(ApiFixture f)
{
    private static readonly TimeZoneInfo Ist = TimeZoneInfo.FindSystemTimeZoneById("India Standard Time");

    /// <summary>A Monday at least <paramref name="minDaysAhead"/> days ahead (no Sunday inside the next days; no holidays exist in the test DB).</summary>
    private static DateTime FutureMonday(int minDaysAhead)
    {
        var d = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Ist).Date.AddDays(minDaysAhead);
        while (d.DayOfWeek != DayOfWeek.Monday) d = d.AddDays(1);
        return d;
    }

    private async Task<(int Personal, int Casual)> MastersAsync()
    {
        var personal = await f.ScalarAsync<int>("SELECT PurposeID FROM dbo.AppLeavePurposeMaster WHERE PurposeCode = 'PERSONAL'");
        var casual = await f.ScalarAsync<int>("SELECT LeaveTypeID FROM dbo.AppLeaveTypeMaster WHERE LeaveTypeCode = 'CL'");
        return (personal, casual);
    }

    private static LeaveSubmitRequest FullDay(int type, int purpose, DateTime from, int days) => new()
    {
        LeaveRequestId = Guid.NewGuid(), LeaveKind = LeaveKind.FullDay, LeaveTypeId = type, PurposeId = purpose, FromDateLocal = from, DayCount = days,
        Remarks = "Family function", DeviceCreatedUtc = DateTime.UtcNow
    };

    private static LeaveDecisionRequest Decision(LeaveDecision d, string remarks = "") => new() { DecisionIntentId = Guid.NewGuid(), Decision = d, Remarks = remarks, DeviceDecisionUtc = DateTime.UtcNow };

    [Fact]
    public async Task Manager_approves_own_team_only_never_self_no_double_approval_and_the_ledger_is_debited_once()
    {
        var (purpose, casual) = await MastersAsync();
        var dept = await f.CreateDepartmentAsync(f.NextCode("LD"));
        var manager = await f.NewSessionAsync(Roles.Supervisor, dept, prefix: "LM");
        var other = await f.NewSessionAsync(Roles.Supervisor, dept, prefix: "LX");
        var emp = await f.NewSessionAsync(Roles.Employee, dept, manager.EmployeeId, prefix: "LE");
        var from = FutureMonday(7);
        await f.ExecAsync("INSERT dbo.AppLeaveBalance (EmployeeID, LeaveTypeID, PeriodYear, OpeningDays) VALUES (@e, @t, @y, 10)", new { e = emp.EmployeeId, t = casual, y = from.Year });

        var masters = await (await emp.Http.GetAsync("api/v1/leave/masters")).Read<LeaveMastersResponse>();
        Assert.Equal(emp.EmployeeId, masters.Identity.EmployeeId);
        Assert.Equal("Test " + manager.Code, masters.Identity.ReportingManagerName);
        Assert.DoesNotContain(masters.Purposes, p => p.RequiresEligibility); // maternity hidden without eligibility

        var req = FullDay(casual, purpose, from, 2);
        var submitted = await (await emp.Http.PostJson("api/v1/leave", req)).Read<LeaveSubmitResult>();
        Assert.Equal(LeaveStatus.PendingApproval, submitted.Status);
        Assert.Equal(from.AddDays(1), submitted.ToDateLocal);
        Assert.Equal(2m, submitted.DayCount);
        Assert.True((await (await emp.Http.PostJson("api/v1/leave", req)).Read<LeaveSubmitResult>()).AlreadyExisted);
        Assert.True(await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppNotification WHERE EmployeeID = @m AND Category = 'Leave' AND ReferenceID = @id",
            new { m = manager.EmployeeId, id = req.LeaveRequestId }) == 1);
        var approvals = await (await manager.Http.GetAsync("api/v1/leave/approvals")).Read<List<LeaveRequestDto>>();
        Assert.Contains(approvals, a => a.LeaveRequestId == req.LeaveRequestId && a.CanDecide);
        Assert.DoesNotContain(await (await other.Http.GetAsync("api/v1/leave/approvals")).Read<List<LeaveRequestDto>>(), a => a.LeaveRequestId == req.LeaveRequestId);

        // not others' team
        Assert.Equal(HttpStatusCode.NotFound, (await other.Http.PostJson($"api/v1/leave/{req.LeaveRequestId}/decision", Decision(LeaveDecision.Approve))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Http.GetAsync($"api/v1/leave/{req.LeaveRequestId}")).StatusCode);
        // not self (the seeded Supervisor role has no self-service codes; give the manager the Employee role as well)
        await f.AddRoleAsync(manager.EmployeeId, Roles.Employee);
        var own = FullDay(casual, purpose, from.AddDays(14), 1);
        Assert.Equal(HttpStatusCode.OK, (await manager.Http.PostJson("api/v1/leave", own)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.Http.PostJson($"api/v1/leave/{own.LeaveRequestId}/decision", Decision(LeaveDecision.Approve))).StatusCode);
        // the employee cannot approve his own request either (no leave.approve.team)
        Assert.Equal(HttpStatusCode.Forbidden, (await emp.Http.PostJson($"api/v1/leave/{req.LeaveRequestId}/decision", Decision(LeaveDecision.Approve))).StatusCode);
        // reject needs remarks
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.Http.PostJson($"api/v1/leave/{req.LeaveRequestId}/decision", Decision(LeaveDecision.Reject))).StatusCode);

        var approve = Decision(LeaveDecision.Approve);
        var approved = await (await manager.Http.PostJson($"api/v1/leave/{req.LeaveRequestId}/decision", approve)).Read<LeaveActionResult>();
        Assert.Equal(LeaveStatus.Approved, approved.Status);
        Assert.True((await (await manager.Http.PostJson($"api/v1/leave/{req.LeaveRequestId}/decision", approve)).Read<LeaveActionResult>()).AlreadyProcessed);
        Assert.Equal(HttpStatusCode.Conflict, (await manager.Http.PostJson($"api/v1/leave/{req.LeaveRequestId}/decision", Decision(LeaveDecision.Approve))).StatusCode);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppLeaveApproval WHERE LeaveRequestID = @id", new { id = req.LeaveRequestId }));
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppLeaveBalanceLedger WHERE LeaveRequestID = @id AND EntryType = 'Debit' AND Days = -2",
            new { id = req.LeaveRequestId }));
        var balance = await (await emp.Http.GetAsync($"api/v1/leave/balance?year={from.Year}")).Read<LeaveBalanceResponse>();
        Assert.Equal(8m, balance.Items.Single(b => b.LeaveTypeId == casual).Available);
        Assert.Null(balance.Items.Single(b => b.Code == LeaveTypeCodes.Sick).Available); // not maintained ⇒ null, never invented

        // withdraw an approved future leave ⇒ reversal; idempotent
        var withdraw = new LeaveWithdrawRequest { WithdrawIntentId = Guid.NewGuid(), Reason = "Function postponed" };
        Assert.Equal(LeaveStatus.Cancelled, (await (await emp.Http.PostJson($"api/v1/leave/{req.LeaveRequestId}/withdraw", withdraw)).Read<LeaveActionResult>()).Status);
        Assert.True((await (await emp.Http.PostJson($"api/v1/leave/{req.LeaveRequestId}/withdraw", withdraw)).Read<LeaveActionResult>()).AlreadyProcessed);
        Assert.Equal(10m, (await (await emp.Http.GetAsync($"api/v1/leave/balance?year={from.Year}")).Read<LeaveBalanceResponse>()).Items.Single(b => b.LeaveTypeId == casual).Available);
        Assert.Equal(new[] { "Submitted", "Approved", "Withdrawn" },
            (await (await f.OpenAsync()).QueryActionsAsync(req.LeaveRequestId)).ToArray());
    }

    [Fact]
    public async Task Multi_level_approval_follows_the_manager_chain()
    {
        var (purpose, casual) = await MastersAsync();
        var dept = await f.CreateDepartmentAsync(f.NextCode("LD"));
        var top = await f.NewSessionAsync(Roles.Supervisor, dept, prefix: "L2");
        var mid = await f.NewSessionAsync(Roles.Supervisor, dept, top.EmployeeId, prefix: "L1");
        var emp = await f.NewSessionAsync(Roles.Employee, dept, mid.EmployeeId, prefix: "LE");
        await f.SetSettingAsync(SettingKeys.LeaveApprovalLevels, "2");
        try
        {
            var req = FullDay(casual, purpose, FutureMonday(21), 1);
            Assert.Equal(HttpStatusCode.OK, (await emp.Http.PostJson("api/v1/leave", req)).StatusCode);
            Assert.Equal(2, await f.ScalarAsync<int>("SELECT RequiredLevels FROM dbo.AppLeaveRequest WHERE LeaveRequestID = @id", new { id = req.LeaveRequestId }));
            // level 2 approver cannot jump the queue
            Assert.Equal(HttpStatusCode.Forbidden, (await top.Http.PostJson($"api/v1/leave/{req.LeaveRequestId}/decision", Decision(LeaveDecision.Approve))).StatusCode);
            var l1 = await (await mid.Http.PostJson($"api/v1/leave/{req.LeaveRequestId}/decision", Decision(LeaveDecision.Approve))).Read<LeaveActionResult>();
            Assert.Equal(LeaveStatus.PendingApproval, l1.Status);
            Assert.Equal(2, l1.CurrentLevel);
            Assert.Equal(HttpStatusCode.Forbidden, (await mid.Http.PostJson($"api/v1/leave/{req.LeaveRequestId}/decision", Decision(LeaveDecision.Approve))).StatusCode);
            var l2 = await (await top.Http.PostJson($"api/v1/leave/{req.LeaveRequestId}/decision", Decision(LeaveDecision.Approve))).Read<LeaveActionResult>();
            Assert.Equal(LeaveStatus.Approved, l2.Status);
            Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppLeaveBalanceLedger WHERE LeaveRequestID = @id AND EntryType = 'Debit'", new { id = req.LeaveRequestId }));

            // clarification round-trip at level 1
            var req2 = FullDay(casual, purpose, FutureMonday(35), 1);
            await emp.Http.PostJson("api/v1/leave", req2);
            var clarify = await (await mid.Http.PostJson($"api/v1/leave/{req2.LeaveRequestId}/decision", Decision(LeaveDecision.Clarify, "Which function?"))).Read<LeaveActionResult>();
            Assert.Equal(LeaveStatus.ClarificationRequired, clarify.Status);
            var reply = new LeaveRespondRequest { ResponseIntentId = Guid.NewGuid(), Remarks = "Cousin's wedding" };
            Assert.Equal(LeaveStatus.PendingApproval, (await (await emp.Http.PostJson($"api/v1/leave/{req2.LeaveRequestId}/respond", reply)).Read<LeaveActionResult>()).Status);
            Assert.True((await (await emp.Http.PostJson($"api/v1/leave/{req2.LeaveRequestId}/respond", reply)).Read<LeaveActionResult>()).AlreadyProcessed);
        }
        finally { await f.SetSettingAsync(SettingKeys.LeaveApprovalLevels, "1"); }
    }

    [Fact]
    public async Task Restricted_settings_and_overlaps_are_enforced_by_the_server()
    {
        var (purpose, casual) = await MastersAsync();
        var shortType = await f.ScalarAsync<int>("SELECT LeaveTypeID FROM dbo.AppLeaveTypeMaster WHERE LeaveTypeCode = 'SHL'");
        var emp = await f.NewSessionAsync(prefix: "LR");
        var day = FutureMonday(42);
        var tooLong = new LeaveSubmitRequest
        {
            LeaveRequestId = Guid.NewGuid(), LeaveKind = LeaveKind.Short, LeaveTypeId = shortType, PurposeId = purpose, FromDateLocal = day,
            FromTimeLocal = "10:00", ToTimeLocal = "13:00", Remarks = "Bank", DeviceCreatedUtc = DateTime.UtcNow
        };
        var r = await emp.Http.PostJson("api/v1/leave", tooLong);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        var body = await r.Content.ReadAsStringAsync();
        Assert.Contains("SHORT_LEAVE_TOO_LONG", body);
        Assert.Equal(0, await f.ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppLeaveRequest WHERE LeaveRequestID = @id", new { id = tooLong.LeaveRequestId }));

        var ok = tooLong with { LeaveRequestId = Guid.NewGuid(), ToTimeLocal = "11:30" };
        Assert.Equal(HttpStatusCode.OK, (await emp.Http.PostJson("api/v1/leave", ok)).StatusCode);
        // full day overlapping the short leave ⇒ LEAVE_OVERLAP
        var overlap = await emp.Http.PostJson("api/v1/leave", FullDay(casual, purpose, day, 1));
        Assert.Equal(HttpStatusCode.BadRequest, overlap.StatusCode);
        using var doc = JsonDocument.Parse(await overlap.Content.ReadAsStringAsync());
        Assert.Contains(doc.RootElement.GetProperty("leaveErrors").EnumerateArray(), e => e.GetProperty("code").GetString() == "LEAVE_OVERLAP");
        // past dates are refused (AllowBackdatedLeave = false)
        var past = await emp.Http.PostJson("api/v1/leave", FullDay(casual, purpose, DateTime.UtcNow.Date.AddDays(-10), 1));
        Assert.Contains("LEAVE_BACKDATED_NOT_ALLOWED", await past.Content.ReadAsStringAsync());
    }
}

internal static class LeaveTestSql
{
    public static async Task<IReadOnlyList<string>> QueryActionsAsync(this Microsoft.Data.SqlClient.SqlConnection cn, Guid id)
    {
        await using (cn)
            return (await Dapper.SqlMapper.QueryAsync<string>(cn, "SELECT Action FROM dbo.AppLeaveAudit WHERE LeaveRequestID = @id ORDER BY LeaveAuditID", new { id })).ToList();
    }
}
