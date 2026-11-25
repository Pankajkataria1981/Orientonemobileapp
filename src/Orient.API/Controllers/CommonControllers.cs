using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Orient.API.Hosting;
using Orient.Application.Common;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Services;

namespace Orient.API.Controllers;

[ApiController, Authorize, Produces("application/json")]
public sealed class EvidenceController(EvidenceService service) : ControllerBase
{
    /// <summary>
    /// multipart/form-data: file field "file" + fields ownerType, ownerId, kind (numbers or names), sha256, capturedUtc (case-insensitive).
    /// The request-size limit of this route is raised to the evidence cap (Api:EvidenceMaxFileBytes + 1 MB); all other routes keep 12 MB.
    /// </summary>
    [HttpPut(ApiRoutes.Evidence.Upload), DisableRequestSizeLimit, RequestFormLimits(MultipartBodyLengthLimit = 64L * 1024 * 1024),
     EnableRateLimiting(RateLimitSettings.IngestPolicy), SyncAudit("evidence"), AuditEvent(Orient.Infrastructure.Audit.AuditModules.Evidence, "EvidenceUploaded", "evidenceId", OnlyFailures = true)]
    public async Task<EvidenceUploadResult> Upload(Guid evidenceId, CancellationToken ct)
    {
        if (HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            size.MaxRequestBodySize = service.MaxRequestFileBytes + 1024 * 1024;
        if (!Request.HasFormContentType) throw OrientApiException.Validation("file", "multipart/form-data with a 'file' field is required.");
        var form = await Request.ReadFormAsync(ct);
        var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault(f => string.Equals(f.Name, "file", StringComparison.OrdinalIgnoreCase))
                   ?? throw OrientApiException.Validation("file", "The 'file' field is required.");
        var v = new Application.Validation.ValidationBuilder();
        OwnerType ownerType = default;
        EvidenceKind kind = default;
        Guid ownerId = default;
        DateTime captured = default;
        if (!Enum.TryParse(form["ownerType"].ToString(), true, out ownerType)) v.Add("ownerType", "Is required (number or name).");
        if (!Guid.TryParse(form["ownerId"].ToString(), out ownerId)) v.Add("ownerId", "Must be a GUID.");
        if (!Enum.TryParse(form["kind"].ToString(), true, out kind)) v.Add("kind", "Is required (number or name).");
        var captureText = form["capturedUtc"].ToString();
        if (captureText.Length > 0 && !DateTime.TryParse(captureText, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out captured))
            v.Add("capturedUtc", "Must be an ISO-8601 date/time.");
        v.ThrowIfAny();
        // design §8: evidence upload requires the permission of the owner module (denied ⇒ 403 + AppAuditEvent Denied via [AuditEvent])
        var needed = ownerType switch
        {
            OwnerType.Attendance => new[] { Permissions.AttendanceMark },
            OwnerType.DutySession => new[] { Permissions.DutyStart, Permissions.DutyEnd },
            OwnerType.Visit => new[] { Permissions.VisitCreate, Permissions.VisitCheckIn, Permissions.VisitCheckOut },
            OwnerType.Fuel => new[] { Permissions.FuelCreate },
            _ => Array.Empty<string>()
        };
        if (!needed.Any(HttpContext.Caller().Has)) throw OrientApiException.Forbidden("You do not have permission to upload evidence for this record type.");
        await using var stream = file.OpenReadStream();
        var result = await service.UploadAsync(HttpContext.Caller(), evidenceId,
            new EvidenceUploadMetadata { OwnerType = ownerType, OwnerId = ownerId, Kind = kind, Sha256 = form["sha256"].ToString(), CapturedUtc = captured }, stream, ct);
        HttpContext.SetSyncCounts(1, result.AlreadyExisted ? 0 : 1, result.AlreadyExisted ? 1 : 0, 0);
        return result;
    }

    [HttpPost(ApiRoutes.Evidence.Status)]
    public Task<EvidenceStatusResponse> Status([FromBody] EvidenceStatusRequest request, CancellationToken ct) => service.StatusAsync(HttpContext.Caller(), request, ct);
}

[ApiController, Authorize, Produces("application/json")]
public sealed class SyncController(SyncService service) : ControllerBase
{
    [HttpPost(ApiRoutes.Sync.Status)]
    public Task<SyncStatusResponse> Status([FromBody] SyncStatusRequest request, CancellationToken ct) => service.StatusAsync(HttpContext.Caller(), request, ct);

    [HttpPost(ApiRoutes.Sync.Heartbeat), SyncAudit("sync/heartbeat")]
    public Task<DeviceHeartbeatResponse> Heartbeat([FromBody] DeviceHeartbeatRequest request, CancellationToken ct) => service.HeartbeatAsync(HttpContext.Caller(), request, ct);
}

[ApiController, Produces("application/json")]
public sealed class SettingsController(CommonService service) : ControllerBase
{
    [HttpGet(ApiRoutes.Settings.Get), Authorize]
    public Task<SettingsResponse> Get([FromQuery] long? knownVersion, CancellationToken ct) => service.SettingsAsync(HttpContext.Caller(), knownVersion, ct);

    [HttpGet(ApiRoutes.Settings.Company), AllowAnonymous]
    public async Task<CompanyProfileDto> Company(CancellationToken ct)
    {
        Response.Headers.CacheControl = "public, max-age=300";
        return await service.CompanyAsync(ct);
    }

    /// <summary>Company logo from the evidence store; ETag = SHA-256, cacheable for one day.</summary>
    [HttpGet(ApiRoutes.Settings.CompanyLogo), AllowAnonymous]
    public async Task<IActionResult> Logo(CancellationToken ct)
    {
        var f = await service.LogoAsync(ct);
        Response.Headers.CacheControl = "public, max-age=86400";
        return File(f.Content, f.ContentType, lastModified: f.LastModifiedUtc, entityTag: f.Sha256 is null ? null! : new EntityTagHeaderValue($"\"{f.Sha256}\""));
    }
}

[ApiController, Produces("application/json")]
public sealed class AppUpdateController(CommonService service, IOptions<Orient.Infrastructure.Services.ApiBehaviorOptions> options) : ControllerBase
{
    private void RequireAuthUnlessAnonymousAllowed()
    {
        if (!options.Value.AllowAnonymousAppDownload && User.Identity?.IsAuthenticated != true)
            throw new OrientApiException(401, ErrorCodes.TokenInvalid, "Sign in to check for or download app updates.");
    }

    [HttpGet(ApiRoutes.AppUpdate.Latest), AllowAnonymous]
    public Task<LatestAppResponse> Latest([FromQuery] string? platform, [FromQuery] int? versionCode, CancellationToken ct)
    {
        RequireAuthUnlessAnonymousAllowed();
        return service.LatestAppAsync(platform, versionCode, ct);
    }

    [HttpGet(ApiRoutes.AppUpdate.Download), AllowAnonymous]
    public async Task<IActionResult> Download(int releaseId, CancellationToken ct)
    {
        RequireAuthUnlessAnonymousAllowed();
        var f = await service.DownloadAppAsync(releaseId, ct);
        if (f.Sha256 is not null) Response.Headers["X-Content-SHA256"] = f.Sha256;
        return File(f.Content, f.ContentType, f.FileName, f.LastModifiedUtc, f.Sha256 is null ? null! : new EntityTagHeaderValue($"\"{f.Sha256}\""), enableRangeProcessing: true);
    }
}

[ApiController, Authorize, Produces("application/json")]
public sealed class CommonController(CommonService service, ReportService reports) : ControllerBase
{
    /// <summary>Own timeline, or another employee's with tracking.view.history + scope (?employeeId&amp;dateLocal=yyyy-MM-dd).</summary>
    [HttpGet(ApiRoutes.Common.Activity)]
    public Task<IReadOnlyList<ActivityEventDto>> Activity([FromQuery] int? employeeId, [FromQuery] DateTime? dateLocal, CancellationToken ct) =>
        service.ActivityAsync(HttpContext.Caller(), employeeId, dateLocal, ct);

    [HttpGet(ApiRoutes.Common.Notifications)]
    public Task<IReadOnlyList<NotificationDto>> Notifications([FromQuery] bool unreadOnly = false, [FromQuery] int take = 100, CancellationToken ct = default) =>
        service.NotificationsAsync(HttpContext.Caller(), unreadOnly, take, ct);

    [HttpPost(ApiRoutes.Common.NotificationRead), AuditEvent(Orient.Infrastructure.Audit.AuditModules.Sync, "NotificationRead", "id", OnlyFailures = true)]
    public async Task<IActionResult> Read(long id, CancellationToken ct)
    {
        await service.MarkReadAsync(HttpContext.Caller(), id, ct);
        return NoContent();
    }

    /// <summary>JSON (default) or CSV (?format=csv, needs report.export). Excel/PDF exports are produced by the Admin portal.</summary>
    [HttpGet(ApiRoutes.Common.Reports), RequirePermission(Permissions.ReportView), AuditEvent(Orient.Infrastructure.Audit.AuditModules.Reports, "ReportViewed", "reportCode", Sensitive = true)]
    public async Task<IActionResult> Report(string reportCode, [FromQuery] string? format, CancellationToken ct)
    {
        format = (format ?? "json").ToLowerInvariant();
        if (format is "xlsx" or "pdf")
            throw OrientApiException.Validation("format", "Excel and PDF exports are available in the Admin portal; the API serves json and csv.");
        if (format is not ("json" or "csv")) throw OrientApiException.Validation("format", "Use json or csv.");
        var query = Request.Query.Where(q => q.Key != "format").ToDictionary(q => q.Key, q => (string?)q.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        var r = await reports.RunAsync(HttpContext.Caller(), reportCode, query, format == "csv", ct);
        if (format == "csv")
            return File(ReportService.ToCsv(r), "text/csv; charset=utf-8", $"{r.ReportCode}-{r.GeneratedUtc:yyyyMMddHHmm}.csv");
        return Ok(new { reportCode = r.ReportCode, generatedUtc = r.GeneratedUtc, columns = r.Columns, rows = r.Rows });
    }
}
