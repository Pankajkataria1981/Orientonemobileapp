using System.IO.Compression;
using System.Net;
using System.Security.Claims;
using System.Text;
using Dapper;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Orient.Admin.Controllers;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Admin.Services;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure;
using Orient.Infrastructure.Access;
using Orient.Infrastructure.Leave;

namespace Orient.Tests.Admin;

/// <summary>
/// Enterprise-module portal tests (design §10): the REAL portal controllers/services wired exactly like Program.cs
/// (AddOrientCore + AddOrientEnterpriseServices + portal registrations, CURRENT permissions from IPermissionResolver) against a
/// throwaway SQL Server 2014 database created by the production migration runner. Employees, files and broadcasts are fixtures of
/// that throwaway database / temp folder only.
/// </summary>
public sealed class EnterprisePortalTests(PortalDbFixture f) : IClassFixture<PortalDbFixture>, IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "orient-admt-" + Guid.NewGuid().ToString("N")[..10]);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { /* best effort */ }
    }

    /// <summary>Fixed HttpContext (the framework accessor is AsyncLocal-based and would not flow out of the async sign-in helper).</summary>
    private sealed class FixedAccessor(HttpContext ctx) : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get => ctx; set { } }
    }

    private sealed class FakeUrl(ActionContext ctx) : IUrlHelper
    {
        public ActionContext ActionContext => ctx;
        public string? Action(UrlActionContext actionContext) => "/" + actionContext.Controller + "/" + actionContext.Action;
        public string? Content(string? contentPath) => contentPath;
        public bool IsLocalUrl(string? url) => url?.StartsWith('/') == true;
        public string? Link(string? routeName, object? values) => "/";
        public string? RouteUrl(UrlRouteContext routeContext) => "/";
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    /// <summary>A request scope "signed in" as <paramref name="employeeId"/> (cookie principal + current access, like the middleware).</summary>
    private sealed class Portal : IAsyncDisposable
    {
        public required ServiceProvider Root { get; init; }
        public required AsyncServiceScope Scope { get; init; }
        public required DefaultHttpContext Http { get; init; }
        public IServiceProvider Services => Scope.ServiceProvider;

        public T Controller<T>() where T : Controller
        {
            var c = ActivatorUtilities.CreateInstance<T>(Services);
            c.ControllerContext = new ControllerContext { HttpContext = Http };
            c.TempData = new TempDataDictionary(Http, new NoTempData());
            c.Url = new FakeUrl(c.ControllerContext);
            return c;
        }

        public async ValueTask DisposeAsync()
        {
            await Scope.DisposeAsync();
            await Root.DisposeAsync();
        }
    }

    private async Task<Portal> SignInAsync(int employeeId)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = f.ConnectionString,
            ["EvidenceStorage:RootPath"] = Path.Combine(_root, "evidence"),
            ["SalarySlipStorage:RootPath"] = Path.Combine(_root, "slips"),
            ["Access:PermissionCacheSeconds"] = "0",
            ["Organisation:TimeZoneId"] = "India Standard Time",
            ["AvScannerPath"] = ""
        }).Build();
        Directory.CreateDirectory(Path.Combine(_root, "evidence"));
        Directory.CreateDirectory(Path.Combine(_root, "slips"));

        string code;
        await using (var cn = new SqlConnection(f.ConnectionString))
            code = await cn.ExecuteScalarAsync<string>("SELECT EmployeeCode FROM dbo.AppEmployee WHERE EmployeeID = @employeeId", new { employeeId }) ?? "";
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        http.Request.Headers.UserAgent = "Orient.Tests.Admin";
        http.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(OrientClaims.EmployeeId, employeeId.ToString()), new Claim(OrientClaims.EmployeeCode, code), new Claim(PortalClaims.FullName, code)
        }, CookieAuthenticationDefaults.AuthenticationScheme));

        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSingleton<IConfiguration>(config);
        s.AddOrientCore(config);
        s.AddOrientEnterpriseServices(config);
        s.AddSingleton<IHttpContextAccessor>(new FixedAccessor(http));
        s.AddSingleton<PortalTime>();
        s.AddScoped<ICurrentUser, CurrentUser>();
        s.AddScoped<IScopeResolver, ScopeResolver>();
        s.AddScoped<PortalActor>();
        s.AddSingleton<Db>();
        s.AddScoped<PortalAudit>();
        s.AddScoped<DataAccessLogger>();
        s.AddPortalRepositories();
        s.AddPortalServices();
        var root = s.BuildServiceProvider();
        var scope = root.CreateAsyncScope();
        http.RequestServices = scope.ServiceProvider;
        // what PortalAccessMiddleware does for every request
        http.Items[PortalAccessItems.Key] = await root.GetRequiredService<IPermissionResolver>().GetAsync(employeeId);
        return new Portal { Root = root, Scope = scope, Http = http };
    }

    private async Task<int> EmployeeAsync(string prefix, string role, int? managerId = null)
    {
        var id = await f.EmployeeAsync(prefix + Guid.NewGuid().ToString("N")[..6], role);
        if (managerId is not null)
        {
            await using var cn = new SqlConnection(f.ConnectionString);
            await cn.ExecuteAsync("UPDATE dbo.AppEmployee SET ManagerEmployeeID = @managerId WHERE EmployeeID = @id", new { managerId, id });
        }
        return id;
    }

    private static string? Error(Controller c) => c.TempData["Error"] as string;

    // ------------------------------------------------------------------------------------------------ access management
    [Fact]
    public async Task Access_management_refuses_granting_a_permission_the_admin_lacks_and_refuses_touching_a_SuperAdmin()
    {
        var admin = await EmployeeAsync("AD", Roles.Admin);
        var worker = await EmployeeAsync("EM", Roles.Employee);
        var super = await EmployeeAsync("SA", Roles.SuperAdmin);
        await using var portal = await SignInAsync(admin);
        Assert.False(portal.Services.GetRequiredService<ICurrentUser>().Has(Permissions.RoleManage));   // Admin does not hold role.manage

        var c = portal.Controller<AccessController>();
        await c.Save(worker, new AccessForm
        {
            Overrides = new List<OverrideField> { new() { Code = Permissions.RoleManage, Effect = "G" } }, Reason = "escalation attempt"
        }, TestContext.Current.CancellationToken);
        Assert.Contains("role.manage", Error(c));

        var c2 = portal.Controller<AccessController>();
        await c2.Save(super, new AccessForm
        {
            Overrides = new List<OverrideField> { new() { Code = Permissions.FuelView, Effect = "D" } }, Reason = "takeover attempt"
        }, TestContext.Current.CancellationToken);
        Assert.Contains("SuperAdmin", Error(c2));

        await using var cn = new SqlConnection(f.ConnectionString);
        Assert.Equal(0, await cn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppUserPermissionOverride WHERE EmployeeID IN (@worker, @super)", new { worker, super }));
        Assert.Equal(0, await cn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.AppAuditEvent WHERE ModuleName = 'Access' AND ActionName = 'UserAccessChanged' AND EntityID IN (@w, @s)",
            new { w = worker.ToString(), s = super.ToString() }));
    }

    [Fact]
    public async Task Deny_override_persists_is_audited_with_reason_and_is_enforced_by_the_portal_immediately()
    {
        var admin = await EmployeeAsync("AD", Roles.Admin);
        var worker = await EmployeeAsync("EM", Roles.Employee);
        const string reason = "Vehicle withdrawn — no fuel claims until further notice";
        await using (var portal = await SignInAsync(admin))
        {
            var c = portal.Controller<AccessController>();
            await c.Save(worker, new AccessForm
            {
                Overrides = new List<OverrideField> { new() { Code = Permissions.FuelCreate, Effect = "D", Until = DateTime.Today.AddDays(30) } }, Reason = reason
            }, TestContext.Current.CancellationToken);
            Assert.Null(Error(c));
        }

        await using var cn = new SqlConnection(f.ConnectionString);
        var row = await cn.QuerySingleAsync<(string Effect, string Reason, DateTime? ExpiresUtc, int CreatedByEmployeeID)>(@"
SELECT o.Effect, o.Reason, o.ExpiresUtc, o.CreatedByEmployeeID FROM dbo.AppUserPermissionOverride AS o JOIN dbo.AppPermission AS p ON p.PermissionID = o.PermissionID
WHERE o.EmployeeID = @worker AND p.PermissionCode = @code", new { worker, code = Permissions.FuelCreate });
        Assert.Equal("D", row.Effect);
        Assert.Equal(reason, row.Reason);
        Assert.Equal(admin, row.CreatedByEmployeeID);
        Assert.NotNull(row.ExpiresUtc);
        var meta = await cn.ExecuteScalarAsync<string>(@"
SELECT TOP (1) AdditionalMetadata FROM dbo.AppAuditEvent WHERE ModuleName = 'Access' AND ActionName = 'UserAccessChanged' AND EntityID = @id AND EmployeeID = @admin
ORDER BY AuditEventID DESC", new { id = worker.ToString(), admin });
        Assert.Contains("no fuel claims", meta);
        Assert.Contains(Permissions.FuelCreate, meta);   // "lost" list

        // the worker's CURRENT permissions (resolver, no cache) no longer contain fuel.create — portal checks use them
        await using var asWorker = await SignInAsync(worker);
        Assert.False(asWorker.Services.GetRequiredService<ICurrentUser>().Has(Permissions.FuelCreate));
        Assert.True(asWorker.Services.GetRequiredService<ICurrentUser>().Has(Permissions.FuelOwn));
        var handler = new PermissionAuthorizationHandler(asWorker.Root.GetRequiredService<IPermissionResolver>(), new FixedAccessor(asWorker.Http));
        var denied = new AuthorizationHandlerContext(new[] { new PermissionRequirement(Permissions.FuelCreate) }, asWorker.Http.User, null);
        await handler.HandleAsync(denied);
        Assert.False(denied.HasSucceeded);
        var allowed = new AuthorizationHandlerContext(new[] { new PermissionRequirement(Permissions.FuelOwn) }, asWorker.Http.User, null);
        await handler.HandleAsync(allowed);
        Assert.True(allowed.HasSucceeded);
    }

    // ------------------------------------------------------------------------------------------------ leave
    private static DateTime NextWorkingDay(int daysAhead)
    {
        var d = DateTime.Today.AddDays(daysAhead);
        while (d.DayOfWeek is DayOfWeek.Sunday or DayOfWeek.Saturday) d = d.AddDays(1);
        return d;
    }

    [Fact]
    public async Task Leave_HR_override_decision_from_the_portal_is_recorded_as_such()
    {
        var manager = await EmployeeAsync("SU", Roles.Supervisor);
        var worker = await EmployeeAsync("EM", Roles.Employee, manager);
        var hr = await EmployeeAsync("HR", Roles.HRManager);
        int typeId, purposeId;
        await using (var cn = new SqlConnection(f.ConnectionString))
        {
            typeId = await cn.ExecuteScalarAsync<int>("SELECT LeaveTypeID FROM dbo.AppLeaveTypeMaster WHERE LeaveTypeCode = 'CL'");
            purposeId = await cn.ExecuteScalarAsync<int>("SELECT PurposeID FROM dbo.AppLeavePurposeMaster WHERE PurposeCode = 'PERSONAL'");
        }
        var leaveId = Guid.NewGuid();
        await using (var asWorker = await SignInAsync(worker))
        {
            var caller = await asWorker.Services.GetRequiredService<PortalActor>().GetAsync(TestContext.Current.CancellationToken);
            var r = await asWorker.Services.GetRequiredService<LeaveService>().SubmitAsync(caller, new LeaveSubmitRequest
            {
                LeaveRequestId = leaveId, LeaveKind = LeaveKind.FullDay, LeaveTypeId = typeId, PurposeId = purposeId, FromDateLocal = NextWorkingDay(10), DayCount = 1,
                Remarks = "family function", DeviceCreatedUtc = DateTime.UtcNow
            }, TestContext.Current.CancellationToken);
            Assert.Equal(LeaveStatus.PendingApproval, r.Status);
        }

        await using (var asHr = await SignInAsync(hr))
        {
            var details = (ViewResult)await asHr.Controller<LeaveController>().Details(leaveId, TestContext.Current.CancellationToken);
            var model = Assert.IsType<LeaveDetailsViewModel>(details.Model);
            Assert.True(model.Request.CanDecide);    // leave.admin may decide (as HR override: HR is not the level-1 approver)
            Assert.True(model.IsHr);

            // HR is not the level-1 approver (the manager is): "Reject" without remarks is refused, "Approve" with remarks is an HR override
            var c0 = asHr.Controller<LeaveController>();
            await c0.Decide(leaveId, Guid.NewGuid(), LeaveDecision.Reject, null, TestContext.Current.CancellationToken);
            Assert.Contains("remarks", Error(c0), StringComparison.OrdinalIgnoreCase);
            var c = asHr.Controller<LeaveController>();
            await c.Decide(leaveId, model.DecisionIntentId, LeaveDecision.Approve, "Manager on leave; approved by HR", TestContext.Current.CancellationToken);
            Assert.Null(Error(c));
            // replay of the same intent (double submit) is idempotent
            var c2 = asHr.Controller<LeaveController>();
            await c2.Decide(leaveId, model.DecisionIntentId, LeaveDecision.Approve, "Manager on leave; approved by HR", TestContext.Current.CancellationToken);
            Assert.Null(Error(c2));
        }

        await using var db = new SqlConnection(f.ConnectionString);
        var approvals = (await db.QueryAsync<(byte Decision, int ApproverEmployeeID, string Remarks)>(
            "SELECT Decision, ApproverEmployeeID, Remarks FROM dbo.AppLeaveApproval WHERE LeaveRequestID = @leaveId", new { leaveId })).ToList();
        var a = Assert.Single(approvals);
        Assert.Equal((byte)LeaveDecision.HrOverrideApprove, a.Decision);
        Assert.Equal(hr, a.ApproverEmployeeID);
        Assert.Equal((byte)LeaveStatus.Approved, await db.ExecuteScalarAsync<byte>("SELECT Status FROM dbo.AppLeaveRequest WHERE LeaveRequestID = @leaveId", new { leaveId }));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.AppAuditEvent WHERE ModuleName = 'Leave' AND ActionName = 'LeaveHrOverride' AND EntityID = @id AND EmployeeID = @hr",
            new { id = leaveId.ToString(), hr }));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.AppLeaveAudit WHERE LeaveRequestID = @leaveId AND Action = 'HrOverrideApproved'", new { leaveId }));
    }

    // ------------------------------------------------------------------------------------------------ salary slips
    private static byte[] Pdf(string marker) => Encoding.ASCII.GetBytes(
        "%PDF-1.4\n1 0 obj << /Type /Catalog /Pages 2 0 R >> endobj\n2 0 obj << /Type /Pages /Kids [] /Count 0 >> endobj\n% " + marker +
        "\ntrailer << /Root 1 0 R >>\n%%EOF\n");

    private static IFormFile Zip(params (string Name, byte[] Bytes)[] files)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, bytes) in files)
            {
                var e = zip.CreateEntry(name);
                using var s = e.Open();
                s.Write(bytes);
            }
        ms.Position = 0;
        return new FormFile(ms, 0, ms.Length, "file", "slips.zip") { Headers = new HeaderDictionary(), ContentType = "application/zip" };
    }

    [Fact]
    public async Task Salary_slip_zip_import_reports_imported_duplicate_unmapped_invalid_and_replaced()
    {
        var hr = await EmployeeAsync("HR", Roles.HRManager);
        var worker = await EmployeeAsync("EM", Roles.Employee);
        var card = "C" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var portal = await SignInAsync(hr);
        var mapping = portal.Controller<SalarySlipController>();
        await mapping.SetMapping(worker, card, true, new DateTime(1990, 5, 17), true, "HR master data", null, TestContext.Current.CancellationToken);
        Assert.Null(Error(mapping));

        var first = Pdf("first " + Guid.NewGuid());
        var c1 = portal.Controller<SalarySlipController>();
        var r1 = Assert.IsType<RedirectToActionResult>(await c1.ImportZip(Zip(
            ($"{card}_2026-09.pdf", first),
            ("UNKNOWN99_2026-09.pdf", Pdf("unmapped " + Guid.NewGuid())),
            ($"{card}_2026-08.pdf", Encoding.ASCII.GetBytes("this is not a pdf")),
            ("payslip-september.pdf", Pdf("bad name " + Guid.NewGuid()))), TestContext.Current.CancellationToken));
        Assert.Equal("Batch", r1.ActionName);
        var c2 = portal.Controller<SalarySlipController>();
        var r2 = Assert.IsType<RedirectToActionResult>(await c2.ImportZip(Zip(
            ($"{card}_2026-09.pdf", first),                            // identical bytes as before
            ($"{card}_202609.pdf", Pdf("corrected " + Guid.NewGuid()))), TestContext.Current.CancellationToken));   // same month, new content

        await using var cn = new SqlConnection(f.ConnectionString);
        async Task<Dictionary<string, string>> OutcomesAsync(object batchId) =>
            (await cn.QueryAsync<(string FileName, string Outcome)>("SELECT FileName, Outcome FROM dbo.AppSalarySlipImportItem WHERE BatchID = @batchId",
                new { batchId })).ToDictionary(x => x.FileName, x => x.Outcome);
        var b1 = await OutcomesAsync(r1.RouteValues!["id"]!);
        Assert.Equal(SalarySlipImportOutcomes.Imported, b1[$"{card}_2026-09.pdf"]);
        Assert.Equal(SalarySlipImportOutcomes.UnmappedCard, b1["UNKNOWN99_2026-09.pdf"]);
        Assert.Equal(SalarySlipImportOutcomes.InvalidPdf, b1[$"{card}_2026-08.pdf"]);
        Assert.Equal(SalarySlipImportOutcomes.BadName, b1["payslip-september.pdf"]);
        var b2 = await OutcomesAsync(r2.RouteValues!["id"]!);
        Assert.Equal(SalarySlipImportOutcomes.DuplicateFile, b2[$"{card}_2026-09.pdf"]);
        Assert.Equal(SalarySlipImportOutcomes.Replaced, b2[$"{card}_202609.pdf"]);

        var slip = await cn.QuerySingleAsync<(int SalarySlipID, int Versions)>(@"
SELECT s.SalarySlipID, (SELECT COUNT(*) FROM dbo.AppSalarySlipFileVersion AS v WHERE v.SalarySlipID = s.SalarySlipID) AS Versions
FROM dbo.AppSalarySlip AS s WHERE s.EmployeeID = @worker AND s.SalaryYear = 2026 AND s.SalaryMonth = 9", new { worker });
        Assert.Equal(2, slip.Versions);   // the replaced version is kept

        // mapping audit carries no values; the admin view of a slip is audited
        var mapAudit = await cn.ExecuteScalarAsync<string>(
            "SELECT TOP (1) NewValues FROM dbo.AppAuditLog WHERE Action = 'SalarySlipIdentityChanged' AND EntityID = @id ORDER BY AuditID DESC", new { id = worker.ToString() });
        Assert.DoesNotContain(card, mapAudit);
        Assert.DoesNotContain("1990", mapAudit);
        var pdf = Assert.IsType<FileContentResult>(await portal.Controller<SalarySlipController>().Pdf(slip.SalarySlipID, false, TestContext.Current.CancellationToken));
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(pdf.FileContents, 0, 4));
        Assert.Equal(1, await cn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.AppAuditEvent WHERE ModuleName = 'SalarySlip' AND ActionName = 'AdminSlipViewed' AND EntityID = @id AND EmployeeID = @hr AND EventResult = 'Success'",
            new { id = slip.SalarySlipID.ToString(), hr }));
        Assert.Equal(1, await cn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.AppSalarySlipAccessAudit WHERE EmployeeID = @hr AND RequestedSlipID = @id AND Action = 'View' AND Result = 'Success'",
            new { hr, id = slip.SalarySlipID }));
    }

    // ------------------------------------------------------------------------------------------------ broadcasts
    [Fact]
    public async Task Broadcast_created_from_the_portal_by_a_team_scoped_user_only_reaches_the_team()
    {
        var supervisor = await EmployeeAsync("SU", Roles.Supervisor);
        var member = await EmployeeAsync("TM", Roles.Employee, supervisor);
        var outsider = await EmployeeAsync("OU", Roles.Employee);
        await using var portal = await SignInAsync(supervisor);
        int categoryId;
        await using (var cn0 = new SqlConnection(f.ConnectionString))
            categoryId = await cn0.ExecuteScalarAsync<int>("SELECT TOP (1) CategoryID FROM dbo.AppBroadcastCategory WHERE IsActive = 1 AND IsEmergency = 0 ORDER BY SortOrder");

        // targets outside the team are refused (never silently narrowed) and nothing is stored
        var refusedId = Guid.NewGuid();
        var c1 = portal.Controller<BroadcastController>();
        var refused = Assert.IsType<ViewResult>(await c1.Create(new BroadcastForm
        {
            BroadcastId = refusedId, Title = "Team meeting", Body = "Meeting at 5 pm", CategoryId = categoryId, Priority = 1, EmployeeIds = new List<int> { member, outsider }
        }, null, TestContext.Current.CancellationToken));
        Assert.NotNull(Assert.IsType<BroadcastCreateViewModel>(refused.Model).Error);
        var c2 = portal.Controller<BroadcastController>();
        Assert.IsType<ViewResult>(await c2.Create(new BroadcastForm
        {
            BroadcastId = Guid.NewGuid(), Title = "To everyone", Body = "x", CategoryId = categoryId, Priority = 1, TargetAll = true
        }, null, TestContext.Current.CancellationToken));

        var okId = Guid.NewGuid();
        var c3 = portal.Controller<BroadcastController>();
        var ok = Assert.IsType<RedirectToActionResult>(await c3.Create(new BroadcastForm
        {
            BroadcastId = okId, Title = "Team meeting", Body = "Meeting at 5 pm", CategoryId = categoryId, Priority = 1, EmployeeIds = new List<int> { member }
        }, null, TestContext.Current.CancellationToken));
        Assert.Equal("Report", ok.ActionName);

        await using var cn = new SqlConnection(f.ConnectionString);
        Assert.Equal(0, await cn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppBroadcastMaster WHERE BroadcastID = @refusedId", new { refusedId }));
        var recipients = (await cn.QueryAsync<int>("SELECT EmployeeID FROM dbo.AppBroadcastRecipient WHERE BroadcastID = @okId", new { okId })).ToList();
        Assert.Equal(new[] { member }, recipients);
        Assert.Equal(supervisor, await cn.ExecuteScalarAsync<int>("SELECT SenderEmployeeID FROM dbo.AppBroadcastMaster WHERE BroadcastID = @okId", new { okId }));
        Assert.True(await cn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.AppAuditEvent WHERE ModuleName = 'Broadcast' AND ActionName = 'BroadcastTargetDenied' AND EmployeeID = @supervisor AND EventResult = 'Denied'",
            new { supervisor }) >= 1);

        // a saved group cannot be used to widen the scope either
        var groups = portal.Controller<BroadcastController>();
        await groups.SaveGroup(null, "My field team " + Guid.NewGuid().ToString("N")[..4], null, false, false, TestContext.Current.CancellationToken);
        var groupId = await cn.ExecuteScalarAsync<int>("SELECT MAX(GroupID) FROM dbo.AppBroadcastGroup WHERE OwnerEmployeeID = @supervisor", new { supervisor });
        var add = portal.Controller<BroadcastController>();
        await add.AddMembers(groupId, new List<int> { outsider }, TestContext.Current.CancellationToken);
        Assert.NotNull(Error(add));
        Assert.Equal(0, await cn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppBroadcastGroupMember WHERE GroupID = @groupId", new { groupId }));
    }

    // ------------------------------------------------------------------------------------------------ security dashboard
    [Fact]
    public async Task Security_dashboard_and_investigation_views_are_audited()
    {
        var auditor = await EmployeeAsync("AU", Roles.Auditor);
        var worker = await EmployeeAsync("EM", Roles.Employee);
        await using (var cn0 = new SqlConnection(f.ConnectionString))
            await cn0.ExecuteAsync(@"
INSERT dbo.AppConnectivityEvent (EventID, EmployeeID, EventType, NetworkType, InternetAvailable, DeviceTimeUtc) VALUES (NEWID(), @worker, 'MobileDataLost', 'cellular', 0, DATEADD(MINUTE, -5, SYSUTCDATETIME()));
INSERT dbo.AppGPSIntegrityEvent (EventID, EmployeeID, EventType, Cause, RiskLevel, ReasonCodes, Source, DeviceTimeUtc) VALUES (NEWID(), @worker, 'MockLocationFlag', 'Unknown', 3, 'MockLocationFlag', 'D', SYSUTCDATETIME());",
                new { worker });
        await using var portal = await SignInAsync(auditor);

        var index = Assert.IsType<ViewResult>(await portal.Controller<SecurityDashboardController>().Index(new SecurityFilter(), TestContext.Current.CancellationToken));
        var model = Assert.IsType<SecurityDashboardViewModel>(index.Model);
        Assert.True(model.Kpis.ConnectivityLossEvents >= 1);
        Assert.True(model.Kpis.SuspectedMockLocations >= 1);

        var inv = Assert.IsType<ViewResult>(await portal.Controller<SecurityDashboardController>().Investigate(worker, new SecurityFilter(), TestContext.Current.CancellationToken));
        var timeline = Assert.IsType<SecurityInvestigationViewModel>(inv.Model).Timeline;
        var loss = Assert.Single(timeline, t => t.Source == "Connectivity");
        Assert.Equal(ConnectivityEventTypes.LossDisplayText, loss.DisplayText);
        Assert.Contains(timeline, t => t.Source == "GpsIntegrity" && t.Details!.Contains("device-reported"));

        await using var cn = new SqlConnection(f.ConnectionString);
        Assert.Equal(1, await cn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.AppAuditEvent WHERE ModuleName = 'Security' AND ActionName = 'SecurityDashboardViewed' AND EmployeeID = @auditor", new { auditor }));
        Assert.Equal(1, await cn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.AppAuditEvent WHERE ModuleName = 'Security' AND ActionName = 'SecurityInvestigationViewed' AND EmployeeID = @auditor AND EntityID = @id",
            new { auditor, id = worker.ToString() }));
        Assert.Equal(1, await cn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.AppDataAccessLog WHERE ViewerEmployeeID = @auditor AND SubjectEmployeeID = @worker AND AccessType = 'SecurityInvestigation'", new { auditor, worker }));

        // audit-chain verification needs audit.view (Auditor holds it) and is itself audited
        var verify = Assert.IsType<ViewResult>(await portal.Controller<SecurityDashboardController>().VerifyChain(TestContext.Current.CancellationToken));
        Assert.True(Assert.IsType<SecurityDashboardViewModel>(verify.Model).Chain!.IsValid);
        Assert.Equal(1, await cn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.AppAuditEvent WHERE ActionName = 'AuditEventChainVerified' AND EmployeeID = @auditor", new { auditor }));
    }

    // ------------------------------------------------------------------------------------------------ portal-wide
    [Fact]
    public async Task Portal_audit_also_writes_the_central_audit_event_and_team_scope_is_the_whole_hierarchy()
    {
        var supervisor = await EmployeeAsync("SU", Roles.Supervisor);
        var direct = await EmployeeAsync("D1", Roles.Employee, supervisor);
        var indirect = await EmployeeAsync("D2", Roles.Employee, direct);
        var stranger = await EmployeeAsync("XX", Roles.Employee);
        await using var portal = await SignInAsync(supervisor);
        var scopes = portal.Services.GetRequiredService<IScopeResolver>();
        Assert.True(await scopes.CanAccessEmployeeAsync(indirect, TestContext.Current.CancellationToken));    // I-06: team = full hierarchy
        Assert.False(await scopes.CanAccessEmployeeAsync(stranger, TestContext.Current.CancellationToken));

        var audit = portal.Services.GetRequiredService<PortalAudit>();
        var marker = "marker-" + Guid.NewGuid().ToString("N")[..8];
        await audit.WriteAsync("TestPortalAction", "AppSettings", marker, null, new { Note = marker }, TestContext.Current.CancellationToken);
        await using var cn = new SqlConnection(f.ConnectionString);
        Assert.Equal(1, await cn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.AppAuditLog WHERE EntityID = @marker", new { marker }));
        var ev = await cn.QuerySingleAsync<(string ModuleName, string EventCategory, int EmployeeID)>(
            "SELECT ModuleName, EventCategory, EmployeeID FROM dbo.AppAuditEvent WHERE EntityID = @marker AND ActionName = 'TestPortalAction'", new { marker });
        Assert.Equal(("Settings", "Admin", supervisor), ev);
    }
}
