using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Net.Http.Headers;
using Orient.API.Hosting;
using Orient.Application.Common;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Access;
using Orient.Infrastructure.Audit;
using Orient.Infrastructure.Broadcasts;
using Orient.Infrastructure.DeviceSecurity;
using Orient.Infrastructure.Leave;
using Orient.Infrastructure.SalarySlips;

namespace Orient.API.Controllers;

// Enterprise modules (docs/ENTERPRISE_MODULES_DESIGN.md §8). Every action: explicit permission (current DB permissions),
// scope/ownership in the service, [AuditEvent] for success/failure/denied (services write the richer business events).

[ApiController, Authorize, Produces("application/json")]
public sealed class AccessController(AccessControlService service) : ControllerBase
{
    /// <summary>The caller's current permissions, data scope and dynamic menu (+ device snapshot). Any signed-in device.</summary>
    [HttpGet(ApiRoutes.Access.Me), AuditEvent(AuditModules.Access, "AccessDownloaded", Category = AuditEventCategory.Access)]
    public Task<MyAccessResponse> Me(CancellationToken ct) => service.GetMyAccessAsync(HttpContext.Caller(), ct);

    [HttpGet(ApiRoutes.Access.User), RequirePermission(Permissions.AccessManage),
     AuditEvent(AuditModules.Access, "UserAccessViewed", "employeeId", EntityType = "Employee", Category = AuditEventCategory.Access, Sensitive = true)]
    public Task<UserAccessDto> GetUser(int employeeId, CancellationToken ct) => service.GetUserAccessAsync(HttpContext.Caller(), employeeId, ct);

    [HttpPut(ApiRoutes.Access.User), RequirePermission(Permissions.AccessManage),
     AuditEvent(AuditModules.Access, "UserAccessChanged", "employeeId", EntityType = "Employee", Category = AuditEventCategory.Access, OnlyFailures = true)]
    public Task<UpdateUserAccessResult> UpdateUser(int employeeId, [FromBody] UpdateUserAccessRequest request, CancellationToken ct) =>
        service.UpdateUserAccessAsync(HttpContext.Caller(), employeeId, request, ct);

    [HttpGet(ApiRoutes.Access.Roles), RequirePermission(Permissions.AccessManage, Permissions.RoleManage)]
    public Task<AccessRolesResponse> Roles(CancellationToken ct) => service.GetRolesAsync(HttpContext.Caller(), ct);

    [HttpPut(ApiRoutes.Access.RolePermissions), RequirePermission(Permissions.RoleManage),
     AuditEvent(AuditModules.Access, "RolePermissionsChanged", "roleId", EntityType = "Role", Category = AuditEventCategory.Access, OnlyFailures = true)]
    public Task<RoleDto> UpdateRole(int roleId, [FromBody] UpdateRolePermissionsRequest request, CancellationToken ct) =>
        service.UpdateRolePermissionsAsync(HttpContext.Caller(), roleId, request, ct);

    [HttpGet(ApiRoutes.Access.Audit), RequirePermission(Permissions.AccessManage),
     AuditEvent(AuditModules.Access, "PermissionAuditViewed", Category = AuditEventCategory.Access, Sensitive = true)]
    public Task<IReadOnlyList<AccessAuditEntryDto>> Audit([FromQuery] int? employeeId, [FromQuery] DateTime? from, [FromQuery] DateTime? to, CancellationToken ct) =>
        service.GetAuditAsync(HttpContext.Caller(), employeeId, from, to, ct);
}

[ApiController, Authorize, Produces("application/json")]
public sealed class LeaveController(LeaveService service) : ControllerBase
{
    [HttpGet(ApiRoutes.Leave.Masters), RequirePermission(Permissions.LeaveApply, Permissions.LeaveOwn)]
    public Task<LeaveMastersResponse> Masters(CancellationToken ct) => service.MastersAsync(HttpContext.Caller(), ct);

    [HttpPost(ApiRoutes.Leave.Create), RequirePermission(Permissions.LeaveApply), EnableRateLimiting(RateLimitSettings.IngestPolicy), SyncAudit("leave"),
     AuditEvent(AuditModules.Leave, "LeaveSubmitted", OnlyFailures = true)]
    public Task<LeaveSubmitResult> Submit([FromBody] LeaveSubmitRequest request, CancellationToken ct) => service.SubmitAsync(HttpContext.Caller(), request, ct);

    [HttpGet(ApiRoutes.Leave.Mine), RequirePermission(Permissions.LeaveOwn, Permissions.LeaveApply)]
    public Task<IReadOnlyList<LeaveRequestDto>> Mine([FromQuery] DateTime? from, [FromQuery] DateTime? to, CancellationToken ct) =>
        service.MineAsync(HttpContext.Caller(), from, to, ct);

    [HttpGet(ApiRoutes.Leave.Approvals), RequirePermission(Permissions.LeaveApproveTeam, Permissions.LeaveAdmin)]
    public Task<IReadOnlyList<LeaveRequestDto>> Approvals(CancellationToken ct) => service.ApprovalsAsync(HttpContext.Caller(), ct);

    [HttpGet(ApiRoutes.Leave.Balance), RequirePermission(Permissions.LeaveOwn, Permissions.LeaveApply)]
    public Task<LeaveBalanceResponse> Balance([FromQuery] int? year, CancellationToken ct) => service.BalanceAsync(HttpContext.Caller(), year, ct);

    [HttpGet(ApiRoutes.Leave.Team), RequirePermission(Permissions.LeaveViewTeam), AuditEvent(AuditModules.Leave, "LeaveTeamViewed")]
    public Task<IReadOnlyList<LeaveRequestDto>> Team([FromQuery] DateTime? from, [FromQuery] DateTime? to, CancellationToken ct) =>
        service.TeamAsync(HttpContext.Caller(), from, to, ct);

    [HttpGet(ApiRoutes.Leave.Details),
     RequirePermission(Permissions.LeaveOwn, Permissions.LeaveApply, Permissions.LeaveApproveTeam, Permissions.LeaveViewTeam, Permissions.LeaveAdmin),
     AuditEvent(AuditModules.Leave, "LeaveViewed", "id", EntityType = "LeaveRequest", OnlyFailures = true)]
    public Task<LeaveRequestDto> Details(Guid id, CancellationToken ct) => service.DetailsAsync(HttpContext.Caller(), id, ct);

    [HttpPost(ApiRoutes.Leave.Withdraw), RequirePermission(Permissions.LeaveWithdraw),
     AuditEvent(AuditModules.Leave, "LeaveWithdrawn", "id", EntityType = "LeaveRequest", OnlyFailures = true)]
    public Task<LeaveActionResult> Withdraw(Guid id, [FromBody] LeaveWithdrawRequest request, CancellationToken ct) => service.WithdrawAsync(HttpContext.Caller(), id, request, ct);

    [HttpPost(ApiRoutes.Leave.Respond), RequirePermission(Permissions.LeaveApply, Permissions.LeaveOwn),
     AuditEvent(AuditModules.Leave, "LeaveClarificationResponded", "id", EntityType = "LeaveRequest", OnlyFailures = true)]
    public Task<LeaveActionResult> Respond(Guid id, [FromBody] LeaveRespondRequest request, CancellationToken ct) => service.RespondAsync(HttpContext.Caller(), id, request, ct);

    [HttpPost(ApiRoutes.Leave.Decision), RequirePermission(Permissions.LeaveApproveTeam, Permissions.LeaveAdmin),
     AuditEvent(AuditModules.Leave, "LeaveDecision", "id", EntityType = "LeaveRequest", OnlyFailures = true)]
    public Task<LeaveActionResult> Decide(Guid id, [FromBody] LeaveDecisionRequest request, CancellationToken ct) => service.DecideAsync(HttpContext.Caller(), id, request, ct);

    /// <summary>multipart/form-data: file field "file" + fields attachmentId, fileName, contentType, sha256, sizeBytes (case-insensitive).</summary>
    [HttpPost(ApiRoutes.Leave.Attachments), RequirePermission(Permissions.LeaveApply), RequestSizeLimit(12L * 1024 * 1024),
     RequestFormLimits(MultipartBodyLengthLimit = 12L * 1024 * 1024), EnableRateLimiting(RateLimitSettings.IngestPolicy), SyncAudit("leave/attachments"),
     AuditEvent(AuditModules.Leave, "LeaveAttachmentAdded", "id", EntityType = "LeaveRequest", OnlyFailures = true)]
    public async Task<LeaveAttachmentDto> Attachment(Guid id, CancellationToken ct)
    {
        if (!Request.HasFormContentType) throw OrientApiException.Validation("file", "multipart/form-data with a 'file' field is required.");
        var form = await Request.ReadFormAsync(ct);
        var file = form.Files.FirstOrDefault(f => string.Equals(f.Name, "file", StringComparison.OrdinalIgnoreCase))
                   ?? throw OrientApiException.Validation("file", "The 'file' field is required.");
        string F(string name) => form.FirstOrDefault(kv => string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)).Value.ToString();
        if (!Guid.TryParse(F("attachmentId"), out var attachmentId)) throw OrientApiException.Validation("attachmentId", "Must be a GUID.");
        await using var stream = file.OpenReadStream();
        return await service.AddAttachmentAsync(HttpContext.Caller(), id, new LeaveAttachmentUploadMetadata
        {
            AttachmentId = attachmentId, FileName = F("fileName") is { Length: > 0 } n ? n : file.FileName, ContentType = F("contentType"), Sha256 = F("sha256"),
            SizeBytes = long.TryParse(F("sizeBytes"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) ? size : file.Length
        }, stream, ct);
    }
}

[ApiController, Authorize, Produces("application/json")]
public sealed class SalarySlipsController(SalarySlipService service) : ControllerBase
{
    private string? Grant => Request.Headers[ApiRoutes.SalarySlips.GrantHeader].ToString() is { Length: > 0 } g ? g : null;

    /// <summary>Card number + DOB + DOJ against HR data (employee from the token). Generic failure message; values are never logged.</summary>
    [HttpPost(ApiRoutes.SalarySlips.Verify), RequirePermission(Permissions.SalarySlipOwn), EnableRateLimiting(RateLimitSettings.PasswordPolicy)]
    public async Task<SalarySlipVerifyResponse> Verify([FromBody] SalarySlipVerifyRequest request, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        return await service.VerifyAsync(HttpContext.Caller(), request, ct);
    }

    [HttpGet(ApiRoutes.SalarySlips.List), RequirePermission(Permissions.SalarySlipOwn),
     AuditEvent(AuditModules.SalarySlip, "SlipsListed", Category = AuditEventCategory.Security, Sensitive = true)]
    public async Task<SalarySlipListResponse> List(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        return await service.ListAsync(HttpContext.Caller(), Grant, ct);
    }

    /// <summary>?disposition=inline (salaryslip.own) | attachment (salaryslip.download). Another employee's slip ⇒ 404 (+ Denied audit).</summary>
    [HttpGet(ApiRoutes.SalarySlips.Pdf), RequirePermission(Permissions.SalarySlipOwn),
     AuditEvent(AuditModules.SalarySlip, "SlipOpened", "id", EntityType = "SalarySlip", Category = AuditEventCategory.Security, Sensitive = true)]
    [Produces("application/pdf", "application/problem+json")]
    public async Task<IActionResult> Pdf(int id, [FromQuery] string? disposition, CancellationToken ct)
    {
        var f = await service.PdfAsync(HttpContext.Caller(), id, disposition, Grant, ct);
        Response.Headers.CacheControl = "no-store, no-cache";
        Response.Headers.Pragma = "no-cache";
        Response.Headers["X-Content-SHA256"] = f.Sha256;
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (f.AsAttachment) return File(f.Content, "application/pdf", f.FileName);
        Response.Headers.ContentDisposition = new ContentDispositionHeaderValue("inline") { FileNameStar = f.FileName }.ToString();
        return File(f.Content, "application/pdf");
    }
}

[ApiController, Authorize, Produces("application/json")]
public sealed class BroadcastsController(BroadcastService service) : ControllerBase
{
    [HttpGet(ApiRoutes.Broadcasts.Meta), RequirePermission(Permissions.BroadcastCreateTeam, Permissions.BroadcastCreateDept, Permissions.BroadcastCreateAll)]
    public Task<BroadcastMetaResponse> Meta(CancellationToken ct) => service.MetaAsync(HttpContext.Caller(), ct);

    /// <summary>application/json BroadcastCreateRequest, or multipart/form-data with field "request" (the same JSON) and an optional "file".</summary>
    [HttpPost(ApiRoutes.Broadcasts.Create), RequirePermission(Permissions.BroadcastCreateTeam, Permissions.BroadcastCreateDept, Permissions.BroadcastCreateAll),
     RequestSizeLimit(12L * 1024 * 1024), RequestFormLimits(MultipartBodyLengthLimit = 12L * 1024 * 1024), EnableRateLimiting(RateLimitSettings.IngestPolicy),
     AuditEvent(AuditModules.Broadcast, "BroadcastCreated", OnlyFailures = true)]
    [Consumes("application/json", "multipart/form-data")]
    public async Task<BroadcastCreateResult> Post(CancellationToken ct)
    {
        BroadcastCreateRequest? request;
        BroadcastAttachmentUpload? attachment = null;
        if (Request.HasFormContentType)
        {
            var form = await Request.ReadFormAsync(ct);
            var json = form.FirstOrDefault(kv => string.Equals(kv.Key, "request", StringComparison.OrdinalIgnoreCase)).Value.ToString();
            request = string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<BroadcastCreateRequest>(json, ApiJson.Options);
            if (form.Files.FirstOrDefault(f => string.Equals(f.Name, "file", StringComparison.OrdinalIgnoreCase)) is { Length: > 0 } file)
            {
                if (file.Length > BroadcastService.MaxAttachmentBytes) throw new OrientApiException(413, ErrorCodes.EvidenceTooLarge, "The attachment exceeds 10 MB.");
                using var ms = new MemoryStream();
                await file.CopyToAsync(ms, ct);
                attachment = new BroadcastAttachmentUpload(ms.ToArray(), file.FileName);
            }
        }
        else request = await JsonSerializer.DeserializeAsync<BroadcastCreateRequest>(Request.Body, ApiJson.Options, ct);
        if (request is null) throw OrientApiException.Validation("body", "A BroadcastCreateRequest is required.");
        return await service.CreateAsync(HttpContext.Caller(), request, attachment, ct);
    }

    [HttpGet(ApiRoutes.Broadcasts.Inbox), RequirePermission(Permissions.BroadcastView)]
    public Task<BroadcastInboxResponse> Inbox([FromQuery] DateTime? since, CancellationToken ct) => service.InboxAsync(HttpContext.Caller(), since, ct);

    [HttpPost(ApiRoutes.Broadcasts.Read), RequirePermission(Permissions.BroadcastView), AuditEvent(AuditModules.Broadcast, "BroadcastRead", "id", OnlyFailures = true)]
    public async Task<IActionResult> Read(Guid id, [FromBody] BroadcastReadRequest? request, CancellationToken ct)
    {
        await service.MarkReadAsync(HttpContext.Caller(), id, request ?? new BroadcastReadRequest(), ct);
        return NoContent();
    }

    [HttpPost(ApiRoutes.Broadcasts.Ack), RequirePermission(Permissions.BroadcastView), AuditEvent(AuditModules.Broadcast, "BroadcastAcknowledged", "id", OnlyFailures = true)]
    public async Task<IActionResult> Ack(Guid id, [FromBody] BroadcastAckRequest request, CancellationToken ct)
    {
        await service.AcknowledgeAsync(HttpContext.Caller(), id, request, ct);
        return NoContent();
    }

    /// <summary>Recipients (broadcast.view), the sender or broadcast.admin; everyone else ⇒ 404.</summary>
    [HttpGet(ApiRoutes.Broadcasts.Attachment), AuditEvent(AuditModules.Broadcast, "BroadcastAttachmentDownloaded", "id", OnlyFailures = true)]
    public async Task<IActionResult> Attachment(Guid id, CancellationToken ct)
    {
        var f = await service.AttachmentAsync(HttpContext.Caller(), id, ct);
        Response.Headers.CacheControl = "private, no-store";
        if (f.Sha256 is not null) Response.Headers["X-Content-SHA256"] = f.Sha256;
        return File(f.Content, f.ContentType, f.FileName);
    }

    [HttpGet(ApiRoutes.Broadcasts.Sent), RequirePermission(Permissions.BroadcastReports)]
    public Task<IReadOnlyList<BroadcastSentItemDto>> Sent([FromQuery] int take = 100, CancellationToken ct = default) => service.SentAsync(HttpContext.Caller(), take, ct);

    [HttpGet(ApiRoutes.Broadcasts.Report), RequirePermission(Permissions.BroadcastReports), AuditEvent(AuditModules.Broadcast, "BroadcastReportViewed", "id", OnlyFailures = true)]
    public Task<BroadcastReportResponse> Report(Guid id, CancellationToken ct) => service.ReportAsync(HttpContext.Caller(), id, ct);
}

[ApiController, Authorize, Produces("application/json")]
public sealed class DevicesController(BroadcastService service) : ControllerBase
{
    [HttpPost(ApiRoutes.Devices.PushToken), AuditEvent(AuditModules.Device, "PushTokenUpdated", Category = AuditEventCategory.Device)]
    public async Task<IActionResult> PushToken([FromBody] PushTokenRequest request, CancellationToken ct)
    {
        await service.SetPushTokenAsync(HttpContext.Caller(), request, ct);
        return NoContent();
    }
}

[ApiController, Authorize, Produces("application/json")]
public sealed class SecurityController(DeviceSecurityService service) : ControllerBase
{
    [HttpPost(ApiRoutes.Security.DeviceEvents), RequirePermission(Permissions.MobileUse), EnableRateLimiting(RateLimitSettings.IngestPolicy), SyncAudit("security/device-events"),
     AuditEvent(AuditModules.Security, "DeviceEventsUploaded", OnlyFailures = true, Category = AuditEventCategory.Device)]
    public async Task<EventIngestResponse> DeviceEvents([FromBody] DeviceEventsRequest request, CancellationToken ct)
    {
        var r = await service.IngestDeviceEventsAsync(HttpContext.Caller(), request, ct);
        HttpContext.SetSyncCounts(r.Items.Count, r.Accepted, r.Duplicates, r.Rejected);
        return r;
    }

    [HttpPost(ApiRoutes.Security.AuditEvents), RequirePermission(Permissions.MobileUse), EnableRateLimiting(RateLimitSettings.IngestPolicy), SyncAudit("security/audit-events")]
    public async Task<EventIngestResponse> AuditEvents([FromBody] AuditEventsRequest request, CancellationToken ct)
    {
        var r = await service.IngestAuditEventsAsync(HttpContext.Caller(), request, ct);
        HttpContext.SetSyncCounts(r.Items.Count, r.Accepted, r.Duplicates, r.Rejected);
        return r;
    }

    [HttpGet(ApiRoutes.Security.Status)]
    public Task<SecurityStatusResponse> Status(CancellationToken ct) => service.StatusAsync(HttpContext.Caller(), ct);

    [HttpGet(ApiRoutes.Security.Alerts), RequirePermission(Permissions.SecurityAlerts),
     AuditEvent(AuditModules.Security, "SecurityAlertsViewed", Category = AuditEventCategory.Security, Sensitive = true)]
    public Task<IReadOnlyList<SecurityAlertDto>> Alerts([FromQuery] bool openOnly = true, [FromQuery] int? employeeId = null, [FromQuery] int take = 200, CancellationToken ct = default) =>
        service.AlertsAsync(HttpContext.Caller(), openOnly, employeeId, take, ct);

    [HttpPost(ApiRoutes.Security.ResolveAlert), RequirePermission(Permissions.SecurityAlerts),
     AuditEvent(AuditModules.Security, "AlertStatusChanged", "id", Category = AuditEventCategory.Security, OnlyFailures = true)]
    public Task<SecurityAlertDto> Resolve(long id, [FromBody] ResolveAlertRequest request, CancellationToken ct) =>
        service.ResolveAlertAsync(HttpContext.Caller(), id, request, ct);
}
