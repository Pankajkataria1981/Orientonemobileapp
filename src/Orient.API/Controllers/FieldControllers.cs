using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Orient.API.Hosting;
using Orient.Application.Common;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Ai;
using Orient.Infrastructure.Audit;
using Orient.Infrastructure.Services;

namespace Orient.API.Controllers;

// Design §8 (last bullet): every mobile endpoint carries an explicit permission, checked against the CURRENT DB permissions.
// High-volume ingestion endpoints audit only failures/denials centrally (AppSyncAudit records every call; services write timeline rows).

[ApiController, Authorize, Produces("application/json")]
public sealed class AttendanceController(AttendanceDutyService service) : ControllerBase
{
    [HttpPost(ApiRoutes.Attendance.Mark), RequirePermission(Permissions.AttendanceMark), EnableRateLimiting(RateLimitSettings.IngestPolicy), SyncAudit("attendance"),
     AuditEvent(AuditModules.Attendance, "AttendanceSubmitted", OnlyFailures = true)]
    public Task<SubmitResult> Mark([FromBody] AttendanceSubmitRequest request, CancellationToken ct) => service.SubmitAttendanceAsync(HttpContext.Caller(), request, ct);

    [HttpGet(ApiRoutes.Attendance.Mine), RequirePermission(Permissions.AttendanceHistory, Permissions.AttendanceMark)]
    public Task<IReadOnlyList<AttendanceDto>> Mine([FromQuery] DateTime? fromUtc, [FromQuery] DateTime? toUtc, CancellationToken ct) =>
        service.MineAsync(HttpContext.Caller(), fromUtc, toUtc, ct);

    [HttpPost(ApiRoutes.Attendance.Verify), RequirePermission(Permissions.AttendanceVerify), AuditEvent(AuditModules.Attendance, "AttendanceReviewed", "id", EntityType = "Attendance")]
    public Task<SubmitResult> Verify(Guid id, [FromBody] ReviewDecisionRequest request, [FromServices] IngestionSupport s, [FromServices] EmployeeDirectory directory, CancellationToken ct) =>
        ReviewService.DecideAsync(s, directory, HttpContext.Caller(), OwnerType.Attendance, id, request, Permissions.AttendanceVerify, ct);
}

[ApiController, Authorize, Produces("application/json")]
public sealed class DutyController(AttendanceDutyService service) : ControllerBase
{
    [HttpPost(ApiRoutes.Duty.Start), RequirePermission(Permissions.DutyStart), EnableRateLimiting(RateLimitSettings.IngestPolicy), SyncAudit("duty/start"),
     AuditEvent(AuditModules.Duty, "DutyStarted", OnlyFailures = true)]
    public Task<SubmitResult> Start([FromBody] DutyStartRequest request, CancellationToken ct) => service.StartDutyAsync(HttpContext.Caller(), request, ct);

    [HttpPost(ApiRoutes.Duty.End), RequirePermission(Permissions.DutyEnd), EnableRateLimiting(RateLimitSettings.IngestPolicy), SyncAudit("duty/end"),
     AuditEvent(AuditModules.Duty, "DutyEnded", OnlyFailures = true)]
    public Task<SubmitResult> End([FromBody] DutyEndRequest request, CancellationToken ct) => service.EndDutyAsync(HttpContext.Caller(), request, ct);

    /// <summary>200 with the active session, or 204 No Content when the employee is not on duty.</summary>
    [HttpGet(ApiRoutes.Duty.Current), RequirePermission(Permissions.DutyStart, Permissions.DutyEnd, Permissions.DutyHistory)]
    public async Task<ActionResult<DutySessionDto>> Current(CancellationToken ct) =>
        await service.CurrentDutyAsync(HttpContext.Caller(), ct) is { } d ? Ok(d) : NoContent();
}

[ApiController, Authorize, Produces("application/json")]
public sealed class TrackingController(TrackingService service) : ControllerBase
{
    /// <summary>Tracking happens only on duty ⇒ duty.start.</summary>
    [HttpPost(ApiRoutes.Tracking.GpsBatch), RequirePermission(Permissions.DutyStart), EnableRateLimiting(RateLimitSettings.IngestPolicy), SyncAudit("tracking/gps-batch"),
     AuditEvent(AuditModules.Tracking, "GpsBatchUploaded", OnlyFailures = true)]
    public async Task<GpsBatchResponse> GpsBatch([FromBody] GpsBatchRequest request, CancellationToken ct)
    {
        var r = await service.IngestAsync(HttpContext.Caller(), request, ct);
        HttpContext.SetSyncCounts(r.Received, r.Inserted, r.Duplicates, r.RejectedIds.Count);
        return r;
    }

    [HttpGet(ApiRoutes.Tracking.Status), RequirePermission(Permissions.TrackingOwn, Permissions.DutyStart, Permissions.DutyEnd)]
    public Task<LiveLocationDto> Status(CancellationToken ct) => service.MyStatusAsync(HttpContext.Caller(), ct);

    [HttpGet(ApiRoutes.Tracking.Latest), RequirePermission(Permissions.TrackingViewLive, Permissions.TrackingViewAll),
     AuditEvent(AuditModules.Tracking, "LiveLocationsViewed", Sensitive = true)]
    public Task<IReadOnlyList<LiveLocationDto>> Latest([FromQuery] int? departmentId, [FromQuery] bool onDutyOnly, CancellationToken ct) =>
        service.LatestAsync(HttpContext.Caller(), departmentId, onDutyOnly, ct);

    /// <summary>Own route: tracking.own. Another employee's route: tracking.view.history + data scope, or tracking.view.all (logged in AppDataAccessLog).</summary>
    [HttpGet(ApiRoutes.Tracking.Route), RequirePermission(Permissions.TrackingOwn, Permissions.TrackingViewHistory, Permissions.TrackingViewAll),
     AuditEvent(AuditModules.Tracking, "RouteViewed", OnlyFailures = true)]
    public Task<RouteResponse> Route([FromQuery] int? employeeId, [FromQuery] DateTime? fromUtc, [FromQuery] DateTime? toUtc, CancellationToken ct) =>
        service.RouteAsync(HttpContext.Caller(), employeeId, fromUtc, toUtc, ct);
}

[ApiController, Authorize, Produces("application/json")]
public sealed class VisitsController(VisitService service) : ControllerBase
{
    [HttpPost(ApiRoutes.Visits.Create), RequirePermission(Permissions.VisitCreate), EnableRateLimiting(RateLimitSettings.IngestPolicy), SyncAudit("visits"),
     AuditEvent(AuditModules.Visit, "VisitCreated", OnlyFailures = true)]
    public Task<SubmitResult> Create([FromBody] VisitCreateRequest request, CancellationToken ct) => service.CreateAsync(HttpContext.Caller(), request, ct);

    [HttpPost(ApiRoutes.Visits.CheckIn), RequirePermission(Permissions.VisitCheckIn), EnableRateLimiting(RateLimitSettings.IngestPolicy), SyncAudit("visits/check-in"),
     AuditEvent(AuditModules.Visit, "VisitCheckIn", "visitId", OnlyFailures = true)]
    public Task<SubmitResult> CheckIn(Guid visitId, [FromBody] VisitCheckInRequest request, CancellationToken ct) => service.CheckInAsync(HttpContext.Caller(), visitId, request, ct);

    [HttpPost(ApiRoutes.Visits.Activity), RequirePermission(Permissions.VisitCheckIn), EnableRateLimiting(RateLimitSettings.IngestPolicy), SyncAudit("visits/activity"),
     AuditEvent(AuditModules.Visit, "VisitActivity", "visitId", OnlyFailures = true)]
    public Task<SubmitResult> Activity(Guid visitId, [FromBody] VisitActivityRequest request, CancellationToken ct) => service.ActivityAsync(HttpContext.Caller(), visitId, request, ct);

    [HttpPost(ApiRoutes.Visits.CheckOut), RequirePermission(Permissions.VisitCheckOut), EnableRateLimiting(RateLimitSettings.IngestPolicy), SyncAudit("visits/check-out"),
     AuditEvent(AuditModules.Visit, "VisitCheckOut", "visitId", OnlyFailures = true)]
    public Task<SubmitResult> CheckOut(Guid visitId, [FromBody] VisitCheckOutRequest request, CancellationToken ct) => service.CheckOutAsync(HttpContext.Caller(), visitId, request, ct);

    [HttpGet(ApiRoutes.Visits.Mine), RequirePermission(Permissions.VisitOwn, Permissions.VisitCreate)]
    public Task<IReadOnlyList<VisitDto>> Mine([FromQuery] DateTime? fromUtc, [FromQuery] DateTime? toUtc, CancellationToken ct) => service.MineAsync(HttpContext.Caller(), fromUtc, toUtc, ct);

    [HttpGet(ApiRoutes.Visits.Assigned), RequirePermission(Permissions.VisitOwn, Permissions.VisitCreate)]
    public Task<IReadOnlyList<VisitAssignmentDto>> Assigned(CancellationToken ct) => service.AssignedAsync(HttpContext.Caller(), ct);

    [HttpGet(ApiRoutes.Visits.Masters), RequirePermission(Permissions.VisitOwn, Permissions.VisitCreate, Permissions.VisitPlan)]
    public Task<VisitMastersDto> Masters(CancellationToken ct) => service.MastersAsync(ct);

    /// <summary>Own visit: visit.own|visit.create. Another employee's visit: visit.view + scope (checked by the service).</summary>
    [HttpGet(ApiRoutes.Visits.Details), RequirePermission(Permissions.VisitOwn, Permissions.VisitCreate, Permissions.VisitView),
     AuditEvent(AuditModules.Visit, "VisitViewed", "visitId", OnlyFailures = true)]
    public Task<VisitDto> Details(Guid visitId, CancellationToken ct) => service.DetailsAsync(HttpContext.Caller(), visitId, ct);

    [HttpPost(ApiRoutes.Visits.Plan), RequirePermission(Permissions.VisitPlan), AuditEvent(AuditModules.Visit, "VisitPlanned")]
    public Task<SubmitResult> Plan([FromBody] VisitPlanRequest request, CancellationToken ct) => service.PlanAsync(HttpContext.Caller(), request, ct);

    [HttpPost(ApiRoutes.Visits.Approve), RequirePermission(Permissions.VisitApprove), AuditEvent(AuditModules.Visit, "VisitReviewed", "visitId", EntityType = "Visit")]
    public Task<SubmitResult> Approve(Guid visitId, [FromBody] ReviewDecisionRequest request, CancellationToken ct) => service.ApproveAsync(HttpContext.Caller(), visitId, request, ct);
}

[ApiController, Authorize, Produces("application/json")]
public sealed class FuelController(FuelService service) : ControllerBase
{
    [HttpPost(ApiRoutes.Fuel.Create), RequirePermission(Permissions.FuelCreate), EnableRateLimiting(RateLimitSettings.IngestPolicy), SyncAudit("fuel"),
     AuditEvent(AuditModules.Fuel, "FuelSubmitted", OnlyFailures = true)]
    public Task<SubmitResult> Create([FromBody] FuelSubmitRequest request, CancellationToken ct) => service.CreateAsync(HttpContext.Caller(), request, ct);

    [HttpPost(ApiRoutes.Fuel.AttachReceipt), RequirePermission(Permissions.FuelCreate), EnableRateLimiting(RateLimitSettings.IngestPolicy), SyncAudit("fuel/receipt"),
     AuditEvent(AuditModules.Fuel, "FuelReceiptAttached", "id", OnlyFailures = true)]
    public Task<SubmitResult> AttachReceipt(Guid id, [FromBody] FuelReceiptAttachRequest request, CancellationToken ct) => service.AttachReceiptAsync(HttpContext.Caller(), id, request, ct);

    [HttpGet(ApiRoutes.Fuel.Mine), RequirePermission(Permissions.FuelOwn, Permissions.FuelCreate)]
    public Task<IReadOnlyList<FuelTransactionDto>> Mine([FromQuery] DateTime? fromUtc, [FromQuery] DateTime? toUtc, CancellationToken ct) => service.MineAsync(HttpContext.Caller(), fromUtc, toUtc, ct);

    [HttpGet(ApiRoutes.Fuel.Vehicles), RequirePermission(Permissions.FuelOwn, Permissions.FuelCreate)]
    public Task<IReadOnlyList<VehicleDto>> Vehicles(CancellationToken ct) => service.VehiclesAsync(HttpContext.Caller(), ct);

    /// <summary>Normalised active fleet plates (plate strings only) for on-device OCR correction.</summary>
    [HttpGet(ApiRoutes.Fuel.VehiclePlates), RequirePermission(Permissions.FuelOwn, Permissions.FuelCreate)]
    public Task<IReadOnlyList<string>> VehiclePlates(CancellationToken ct) => service.VehiclePlatesAsync(ct);

    /// <summary>
    /// The effective fuel-capture workflow (enabled steps, in order, with mandatory flags) resolved for the caller
    /// across Global/Role/User config. The phone follows these steps dynamically; pass the last-seen Version to get
    /// NotModified when nothing changed.
    /// </summary>
    [HttpGet(ApiRoutes.Fuel.CaptureWorkflow), RequirePermission(Permissions.FuelOwn, Permissions.FuelCreate)]
    public async Task<FuelCaptureWorkflowDto> CaptureWorkflow(
        [FromServices] Orient.Application.Abstractions.IFuelWorkflowProvider workflow, [FromQuery] long? knownVersion, CancellationToken ct)
    {
        var version = await workflow.GetVersionAsync(ct);
        var now = DateTime.UtcNow;
        if (knownVersion == version) return new FuelCaptureWorkflowDto { Version = version, GeneratedUtc = now, NotModified = true };
        var steps = await workflow.GetEffectiveAsync(HttpContext.Caller().EmployeeId, ct);
        return new FuelCaptureWorkflowDto
        {
            Version = version,
            GeneratedUtc = now,
            Steps = steps.Select(s => new FuelCaptureStepDto
            {
                Code = s.Code, Name = s.Name, NameHindi = s.NameHindi, EvidenceKind = s.EvidenceKind, Required = s.Required, Order = s.Order
            }).ToList()
        };
    }

    /// <summary>Plain JSON number (km), or 204 No Content when no reading is known.</summary>
    [HttpGet(ApiRoutes.Fuel.LastOdometer), RequirePermission(Permissions.FuelOwn, Permissions.FuelCreate, Permissions.FuelView)]
    public async Task<ActionResult<long>> LastOdometer(int vehicleId, CancellationToken ct) =>
        await service.LastOdometerAsync(HttpContext.Caller(), vehicleId, ct) is { } km ? Ok(km) : NoContent();

    [HttpGet(ApiRoutes.Fuel.Alerts), RequirePermission(Permissions.FuelView), AuditEvent(AuditModules.Fuel, "FraudAlertsViewed")]
    public Task<IReadOnlyList<FraudAlertDto>> Alerts([FromQuery] bool openOnly = true, [FromQuery] int take = 200, CancellationToken ct = default) =>
        service.AlertsAsync(HttpContext.Caller(), openOnly, take, ct);

    [HttpPost(ApiRoutes.Fuel.Verify), RequirePermission(Permissions.FuelVerify), AuditEvent(AuditModules.Fuel, "FuelReviewed", "id", EntityType = "Fuel")]
    public Task<SubmitResult> Verify(Guid id, [FromBody] ReviewDecisionRequest request, CancellationToken ct) => service.VerifyAsync(HttpContext.Caller(), id, request, ct);

    /// <summary>
    /// Capture-time server OCR (ACCURATE pre-fill while online). multipart/form-data: file field "file" (JPEG) + field
    /// "kind" (ServerOcrKind name or number). Runs the server vision model and returns the structured reading. When the
    /// model is unreachable/disabled it returns Available=false so the phone falls back to on-device OCR. The image is
    /// read transiently for OCR only and is not stored here (the evidence upload is a separate call).
    /// </summary>
    [HttpPost(ApiRoutes.Fuel.Ocr), RequirePermission(Permissions.FuelCreate), RequestSizeLimit(12L * 1024 * 1024),
     RequestFormLimits(MultipartBodyLengthLimit = 12L * 1024 * 1024), EnableRateLimiting(RateLimitSettings.IngestPolicy)]
    public async Task<ServerOcrResponse> Ocr([FromServices] IVisionOcrClient ocr, CancellationToken ct)
    {
        if (!Request.HasFormContentType) throw OrientApiException.Validation("file", "multipart/form-data with a 'file' field is required.");
        var form = await Request.ReadFormAsync(ct);
        var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault(f => string.Equals(f.Name, "file", StringComparison.OrdinalIgnoreCase))
                   ?? throw OrientApiException.Validation("file", "The 'file' field is required.");
        if (!Enum.TryParse<ServerOcrKind>(form["kind"].ToString(), true, out var kind) || !Enum.IsDefined(kind))
            throw OrientApiException.Validation("kind", "Is required (ServerOcrKind name or number).");

        // Offload decision stays on the model/transport: when it is unavailable, tell the phone to use on-device OCR.
        if (!await ocr.IsAvailableAsync(ct)) return new ServerOcrResponse { Available = false, Success = false };

        byte[] jpeg;
        await using (var stream = file.OpenReadStream())
        using (var ms = new MemoryStream())
        {
            await stream.CopyToAsync(ms, ct);
            jpeg = ms.ToArray();
        }

        var r = await ocr.ReadAsync(ToDocumentKind(kind), jpeg, ct);
        if (CompositeVisionOcrClient.IsUnavailable(r)) return new ServerOcrResponse { Available = false, Success = false };
        return new ServerOcrResponse
        {
            Available = true,
            Success = r.Success,
            VehicleNumber = r.VehicleNumber,
            Odometer = r.Odometer,
            Rate = r.Rate,
            Quantity = r.Quantity,
            Amount = r.Amount,
            BillNumber = r.BillNumber,
            BillDate = r.BillDate,
            StationName = r.StationName,
            Confidence = r.Confidence
        };
    }

    private static OcrDocumentKind ToDocumentKind(ServerOcrKind kind) => kind switch
    {
        ServerOcrKind.NumberPlate => OcrDocumentKind.NumberPlate,
        ServerOcrKind.Odometer => OcrDocumentKind.Odometer,
        ServerOcrKind.PumpDisplay => OcrDocumentKind.PumpDisplay,
        ServerOcrKind.Receipt => OcrDocumentKind.Receipt,
        _ => throw OrientApiException.Validation("kind", "Unsupported kind.")
    };
}
