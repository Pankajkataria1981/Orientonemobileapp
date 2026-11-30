using Orient.Domain;

namespace Orient.Contracts;

// ---------------------------------------------------------------------------------------------
// All transaction ids are GUIDs generated ON THE DEVICE at the moment of capture. They are the
// idempotency keys: re-sending the same id never creates a duplicate row on the server.
// All times are UTC. DeviceCaptureTimeUtc = device clock; GeoFix.FixTimeUtc = location provider time.
// ---------------------------------------------------------------------------------------------

public sealed record AttendanceSubmitRequest
{
    public Guid AttendanceId { get; init; }
    public AttendanceType AttendanceType { get; init; } = AttendanceType.CheckIn;
    public AttendanceCategory Category { get; init; }
    public int? ReportingLocationId { get; init; }
    public DateTime DeviceCaptureTimeUtc { get; init; }
    public GeoFix? Location { get; init; }
    public DeviceSignals Signals { get; init; } = new();
    public string? Remarks { get; init; }
    public bool CapturedOffline { get; init; }
    public long SettingsVersion { get; init; }
    public IReadOnlyList<EvidenceRef> Evidence { get; init; } = Array.Empty<EvidenceRef>();
}

public sealed record AttendanceDto
{
    public Guid AttendanceId { get; init; }
    public AttendanceType AttendanceType { get; init; }
    public AttendanceCategory Category { get; init; }
    public string? ReportingLocationName { get; init; }
    public DateTime DeviceCaptureTimeUtc { get; init; }
    public DateTime ServerReceivedUtc { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public double? AccuracyMeters { get; init; }
    public double? DistanceFromLocationMeters { get; init; }
    public bool? InsideGeofence { get; init; }
    public VerificationStatus Status { get; init; }
    public RiskLevel Risk { get; init; }
    public IReadOnlyList<string> Flags { get; init; } = Array.Empty<string>();
}

public sealed record DutyStartRequest
{
    public Guid DutySessionId { get; init; }
    public DateTime DeviceStartTimeUtc { get; init; }
    public GeoFix? Location { get; init; }
    public DeviceSignals Signals { get; init; } = new();
    public long SettingsVersion { get; init; }
    public int TrackingIntervalSeconds { get; init; }
    public bool CapturedOffline { get; init; }
    /// <summary>Optional duty-start selfie (EvidenceKind.DutyStartSelfie), uploaded with OwnerType.DutySession.</summary>
    public IReadOnlyList<EvidenceRef> Evidence { get; init; } = Array.Empty<EvidenceRef>();
}

public sealed record DutyEndRequest
{
    public Guid DutySessionId { get; init; }
    public DateTime DeviceEndTimeUtc { get; init; }
    public GeoFix? Location { get; init; }
    /// <summary>"Employee" | "DutyWindowExpired" | "Logout" | "ServerForced"</summary>
    public string EndReason { get; init; } = "Employee";
    public bool CapturedOffline { get; init; }
}

public sealed record DutySessionDto
{
    public Guid DutySessionId { get; init; }
    public DutyStatus Status { get; init; }
    public DateTime StartUtc { get; init; }
    public DateTime? EndUtc { get; init; }
    public int TrackingIntervalSeconds { get; init; }
}

public sealed record GpsPointDto
{
    public Guid GpsEventId { get; init; }
    public Guid? DutySessionId { get; init; }
    public TrackingEventType EventType { get; init; } = TrackingEventType.Location;
    /// <summary>Null for diagnostic events (e.g. GpsUnavailable). Coordinates are never invented.</summary>
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public double? AccuracyMeters { get; init; }
    public double? SpeedMps { get; init; }
    public double? HeadingDegrees { get; init; }
    public double? AltitudeMeters { get; init; }
    public DateTime DeviceCaptureTimeUtc { get; init; }
    public DateTime? FixTimeUtc { get; init; }
    public int? BatteryPercent { get; init; }
    public bool? IsCharging { get; init; }
    public string? Provider { get; init; }
    public bool MockLocationSignal { get; init; }
    public long TrackingSettingsVersion { get; init; }
}

public sealed record GpsBatchRequest
{
    public Guid BatchId { get; init; }
    public IReadOnlyList<GpsPointDto> Points { get; init; } = Array.Empty<GpsPointDto>();
}

public sealed record GpsBatchResponse
{
    public Guid BatchId { get; init; }
    public int Received { get; init; }
    public int Inserted { get; init; }
    public int Duplicates { get; init; }
    /// <summary>Every GpsEventId the server now holds (inserted now or earlier). Client may mark these synced.</summary>
    public IReadOnlyList<Guid> AcceptedIds { get; init; } = Array.Empty<Guid>();
    public IReadOnlyList<Guid> RejectedIds { get; init; } = Array.Empty<Guid>();
}

// ------------------------------- Visits -------------------------------

public sealed record VisitCreateRequest
{
    public Guid VisitId { get; init; }
    /// <summary>When the employee starts a supervisor-planned visit, the assignment id.</summary>
    public Guid? AssignmentId { get; init; }
    public int VisitTypeId { get; init; }
    public int? VisitPurposeId { get; init; }
    public string PartyName { get; init; } = "";
    public string? ContactPerson { get; init; }
    public string? ContactPhone { get; init; }
    public string? Purpose { get; init; }
    public string? PlannedLocationText { get; init; }
    public double? PlannedLatitude { get; init; }
    public double? PlannedLongitude { get; init; }
    public string? Remarks { get; init; }
    public DateTime DeviceCreatedUtc { get; init; }
}

public sealed record VisitCheckInRequest
{
    public Guid VisitId { get; init; }
    public DateTime DeviceCheckInUtc { get; init; }
    public GeoFix? Location { get; init; }
    public string? ResolvedAddress { get; init; }
    public DeviceSignals Signals { get; init; } = new();
    public bool CapturedOffline { get; init; }
    public IReadOnlyList<EvidenceRef> Evidence { get; init; } = Array.Empty<EvidenceRef>();
}

public sealed record VisitActivityRequest
{
    public Guid ActivityId { get; init; }
    public Guid VisitId { get; init; }
    public DateTime DeviceCapturedUtc { get; init; }
    public string? Notes { get; init; }
    public string? WorkDetails { get; init; }
    public string? ContactDetails { get; init; }
    /// <summary>Checklist results; stored server-side as rows in AppVisitChecklistResult.</summary>
    public IReadOnlyList<ChecklistItemDto> Checklist { get; init; } = Array.Empty<ChecklistItemDto>();
    public IReadOnlyList<EvidenceRef> Evidence { get; init; } = Array.Empty<EvidenceRef>();
}

public sealed record ChecklistItemDto
{
    public string Item { get; init; } = "";
    public bool Done { get; init; }
    public string? Remark { get; init; }
}

public sealed record VisitCheckOutRequest
{
    public Guid VisitId { get; init; }
    public DateTime DeviceCheckOutUtc { get; init; }
    public GeoFix? Location { get; init; }
    public VisitOutcome Outcome { get; init; }
    public string? WorkCompleted { get; init; }
    public bool FollowUpRequired { get; init; }
    public DateTime? FollowUpDateUtc { get; init; }
    public string? NextAction { get; init; }
    public string? Remarks { get; init; }
    public bool CapturedOffline { get; init; }
    public IReadOnlyList<EvidenceRef> Evidence { get; init; } = Array.Empty<EvidenceRef>();
}

public sealed record VisitDto
{
    public Guid VisitId { get; init; }
    public Guid? AssignmentId { get; init; }
    public string EmployeeCode { get; init; } = "";
    public string? EmployeeName { get; init; }
    public string VisitType { get; init; } = "";
    public string PartyName { get; init; } = "";
    public string? ContactPerson { get; init; }
    public string? Purpose { get; init; }
    public VisitStatus Status { get; init; }
    public DateTime? CheckInUtc { get; init; }
    public DateTime? CheckOutUtc { get; init; }
    public int? DurationMinutes { get; init; }
    public double? CheckInLatitude { get; init; }
    public double? CheckInLongitude { get; init; }
    public double? CheckOutLatitude { get; init; }
    public double? CheckOutLongitude { get; init; }
    public VisitOutcome? Outcome { get; init; }
    public bool FollowUpRequired { get; init; }
    public VerificationStatus Verification { get; init; }
    public RiskLevel Risk { get; init; }
    public IReadOnlyList<string> Flags { get; init; } = Array.Empty<string>();
}

public sealed record VisitAssignmentDto
{
    public Guid AssignmentId { get; init; }
    public int VisitTypeId { get; init; }
    public string VisitType { get; init; } = "";
    public string PartyName { get; init; } = "";
    public string? ContactPerson { get; init; }
    public string? ContactPhone { get; init; }
    public string? Purpose { get; init; }
    public string? LocationText { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    [System.Text.Json.Serialization.JsonConverter(typeof(LocalDateJsonConverter))]
    public DateTime PlannedDateLocal { get; init; }
    public string? PlannedTimeLocal { get; init; }
    public VisitPriority Priority { get; init; }
    public string? Instructions { get; init; }
    public string? ExpectedOutcome { get; init; }
    public VisitStatus Status { get; init; }
    public Guid? VisitId { get; init; }
}

public sealed record VisitPlanRequest
{
    public Guid AssignmentId { get; init; }
    public int AssignedEmployeeId { get; init; }
    public int VisitTypeId { get; init; }
    public string PartyName { get; init; } = "";
    public string? ContactPerson { get; init; }
    public string? ContactPhone { get; init; }
    public string? Purpose { get; init; }
    public string? LocationText { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    [System.Text.Json.Serialization.JsonConverter(typeof(LocalDateJsonConverter))]
    public DateTime PlannedDateLocal { get; init; }
    public string? PlannedTimeLocal { get; init; }
    public VisitPriority Priority { get; init; } = VisitPriority.Normal;
    public string? Instructions { get; init; }
    public string? ExpectedOutcome { get; init; }
}

public sealed record MasterItemDto
{
    public int Id { get; init; }
    public string Code { get; init; } = "";
    public string Name { get; init; } = "";
    public string? NameHindi { get; init; }
}

public sealed record VisitMastersDto
{
    public IReadOnlyList<MasterItemDto> VisitTypes { get; init; } = Array.Empty<MasterItemDto>();
    public IReadOnlyList<MasterItemDto> Purposes { get; init; } = Array.Empty<MasterItemDto>();
}

// ------------------------------- Fuel -------------------------------

/// <summary>Which fuel document the capture-time server OCR should read. Maps 1:1 to the server vision model's document kinds.</summary>
public enum ServerOcrKind : byte { NumberPlate = 1, Odometer = 2, PumpDisplay = 3, Receipt = 4 }

/// <summary>
/// Result of capture-time server OCR (POST fuel/ocr). When <see cref="Available"/> is false the model is unreachable/disabled
/// and the caller falls back to on-device OCR; when <see cref="Success"/> is false the model ran but read nothing usable.
/// Field values are as read (null when not visible). This is the accurate pre-fill source while the phone is online.
/// </summary>
public sealed record ServerOcrResponse
{
    public bool Available { get; init; }
    public bool Success { get; init; }
    public string? VehicleNumber { get; init; }
    public decimal? Odometer { get; init; }
    public decimal? Rate { get; init; }
    public decimal? Quantity { get; init; }
    public decimal? Amount { get; init; }
    public string? BillNumber { get; init; }
    /// <summary>yyyy-MM-dd as read by the model (parsed tolerantly by the caller).</summary>
    public string? BillDate { get; init; }
    public string? StationName { get; init; }
    public double? Confidence { get; init; }
}

/// <summary>An OCR-able value: what the OCR read, what the employee finally submitted, and why it changed.</summary>
public sealed record OcrValue
{
    public string? DetectedText { get; init; }
    public double? Confidence { get; init; }
    public string FinalValue { get; init; } = "";
    public bool WasCorrected { get; init; }
    public string? CorrectionReason { get; init; }
    public OcrSource Source { get; init; } = OcrSource.Device;
}

public sealed record FuelSubmitRequest
{
    public Guid FuelTransactionId { get; init; }
    public int? VehicleId { get; init; }
    public OcrValue VehicleNumber { get; init; } = new();
    public OcrValue Odometer { get; init; } = new();
    public FuelType FuelType { get; init; }
    public OcrValue Rate { get; init; } = new();
    public OcrValue Quantity { get; init; } = new();
    public OcrValue Amount { get; init; } = new();
    public OcrValue? BillNumber { get; init; }
    public string? FuelStationName { get; init; }
    [System.Text.Json.Serialization.JsonConverter(typeof(NullableLocalDateJsonConverter))]
    public DateTime? BillDateLocal { get; init; }
    public bool ReceiptDeferred { get; init; }
    public DateTime DeviceCaptureTimeUtc { get; init; }
    public GeoFix? Location { get; init; }
    public DeviceSignals Signals { get; init; } = new();
    public bool CapturedOffline { get; init; }
    public long SettingsVersion { get; init; }
    public IReadOnlyList<EvidenceRef> Evidence { get; init; } = Array.Empty<EvidenceRef>();
}

/// <summary>Attaches a receipt that was deferred at submit time (FuelSubmitRequest.ReceiptDeferred = true).</summary>
public sealed record FuelReceiptAttachRequest
{
    public Guid FuelTransactionId { get; init; }
    public OcrValue? BillNumber { get; init; }
    public string? FuelStationName { get; init; }
    [System.Text.Json.Serialization.JsonConverter(typeof(NullableLocalDateJsonConverter))]
    public DateTime? BillDateLocal { get; init; }
    public DateTime DeviceCaptureTimeUtc { get; init; }
    /// <summary>FuelReceiptPhoto and/or FuelReceiptPdf; binaries then go via PUT evidence/{id} with OwnerType.Fuel.</summary>
    public IReadOnlyList<EvidenceRef> Evidence { get; init; } = Array.Empty<EvidenceRef>();
}

public sealed record FuelTransactionDto
{
    public Guid FuelTransactionId { get; init; }
    public string VehicleNumber { get; init; } = "";
    public FuelType FuelType { get; init; }
    public decimal Rate { get; init; }
    public decimal Quantity { get; init; }
    public decimal Amount { get; init; }
    public long OdometerKm { get; init; }
    public long? DistanceSinceLastKm { get; init; }
    public decimal? EfficiencyKmPerUnit { get; init; }
    public string? FuelStationName { get; init; }
    public DateTime DeviceCaptureTimeUtc { get; init; }
    /// <summary>Receipt was deferred at submit time and no receipt evidence has been received yet.</summary>
    public bool ReceiptPending { get; init; }
    /// <summary>Deadline for attaching a deferred receipt (DeviceCaptureTimeUtc + AllowDelayedReceiptHours); null when not deferred.</summary>
    public DateTime? ReceiptDueUtc { get; init; }
    public VerificationStatus Status { get; init; }
    public RiskLevel Risk { get; init; }
    public int RiskScore { get; init; }
    public IReadOnlyList<string> Flags { get; init; } = Array.Empty<string>();
}

public sealed record VehicleDto
{
    public int VehicleId { get; init; }
    public string RegistrationNumber { get; init; } = "";
    public string? MakeModel { get; init; }
    /// <summary>The vehicle's primary / default fuel type.</summary>
    public FuelType FuelType { get; init; }
    /// <summary>Bit set (Orient.Domain FuelTypeSet) of every fuel type the vehicle may take; 0 = legacy (treat as <see cref="FuelType"/> only).</summary>
    public byte AllowedFuelTypes { get; init; }
    public decimal? TankCapacity { get; init; }
    public long? LastOdometerKm { get; init; }
}

public sealed record FraudAlertDto
{
    public long AlertId { get; init; }
    public Guid FuelTransactionId { get; init; }
    public string RuleCode { get; init; } = "";
    public string Explanation { get; init; } = "";
    public int ScoreContribution { get; init; }
    public RiskLevel Risk { get; init; }
    public DateTime CreatedUtc { get; init; }
    public AlertStatus Status { get; init; }
}

/// <summary>One capture step the phone must present, already resolved to this caller's scope and in final order.</summary>
public sealed record FuelCaptureStepDto
{
    /// <summary>Stable step code: Plate | PumpBefore | PumpAfter | Odometer | Receipt | Selfie.</summary>
    public string Code { get; init; } = "";
    public string Name { get; init; } = "";
    public string? NameHindi { get; init; }
    /// <summary>EvidenceKind name the step captures (e.g. FuelNumberPlate).</summary>
    public string EvidenceKind { get; init; } = "";
    public bool Required { get; init; }
    public int Order { get; init; }
}

/// <summary>Effective fuel-capture workflow for the caller. Version lets the phone skip re-pulling when unchanged.</summary>
public sealed record FuelCaptureWorkflowDto
{
    public long Version { get; init; }
    public DateTime GeneratedUtc { get; init; }
    public IReadOnlyList<FuelCaptureStepDto> Steps { get; init; } = Array.Empty<FuelCaptureStepDto>();
    public bool NotModified { get; init; }
}

// ------------------------------- Evidence / Sync -------------------------------

/// <summary>Form fields accompanying PUT evidence/{evidenceId} (multipart/form-data, file field name "file").</summary>
public sealed record EvidenceUploadMetadata
{
    public OwnerType OwnerType { get; init; }
    public Guid OwnerId { get; init; }
    public EvidenceKind Kind { get; init; }
    public string Sha256 { get; init; } = "";
    public DateTime CapturedUtc { get; init; }
}

public sealed record EvidenceUploadResult
{
    public Guid EvidenceId { get; init; }
    public bool AlreadyExisted { get; init; }
    public string Sha256 { get; init; } = "";
    /// <summary>True when every evidence item declared by the owner transaction is now on the server.</summary>
    public bool OwnerComplete { get; init; }
}

public sealed record EvidenceStatusRequest
{
    public IReadOnlyList<Guid> EvidenceIds { get; init; } = Array.Empty<Guid>();
}

public sealed record EvidenceStatusResponse
{
    public IReadOnlyList<Guid> Present { get; init; } = Array.Empty<Guid>();
}

public sealed record SyncStatusRequest
{
    public IReadOnlyList<SyncStatusQuery> Items { get; init; } = Array.Empty<SyncStatusQuery>();
}

public sealed record SyncStatusQuery
{
    public OwnerType OwnerType { get; init; }
    public Guid Id { get; init; }
}

public sealed record SyncStatusItem
{
    public OwnerType OwnerType { get; init; }
    public Guid Id { get; init; }
    public bool Exists { get; init; }
    public VerificationStatus Status { get; init; }
    public RiskLevel Risk { get; init; }
    public IReadOnlyList<Guid> MissingEvidenceIds { get; init; } = Array.Empty<Guid>();
    public string? ReviewerRemarks { get; init; }
}

public sealed record SyncStatusResponse
{
    public IReadOnlyList<SyncStatusItem> Items { get; init; } = Array.Empty<SyncStatusItem>();
    public long SettingsVersion { get; init; }
    public DateTime ServerTimeUtc { get; init; }
    /// <summary>Current AppUserCredential.AccessVersion; when it differs from the cached snapshot the app re-downloads access/me. Null from older servers.</summary>
    public int? AccessVersion { get; init; }
}

public sealed record DeviceHeartbeatRequest
{
    public Guid DeviceId { get; init; }
    public DateTime DeviceTimeUtc { get; init; }
    public int PendingTransactions { get; init; }
    public int PendingGpsPoints { get; init; }
    public int PendingEvidence { get; init; }
    public long LocalStorageBytes { get; init; }
    public DateTime? LastSuccessfulSyncUtc { get; init; }
    public string? LastSyncError { get; init; }
    public bool LocationPermissionGranted { get; init; }
    public bool BackgroundLocationGranted { get; init; }
    public bool LocationServicesEnabled { get; init; }
    public bool BatteryOptimizationIgnored { get; init; }
    public DeviceSignals Signals { get; init; } = new();
    public string AppVersion { get; init; } = "";
}

public sealed record DeviceHeartbeatResponse
{
    public long SettingsVersion { get; init; }
    public DeviceStatus DeviceStatus { get; init; }
    public bool ForceLogout { get; init; }
    public bool UpdateAvailable { get; init; }
    public DateTime ServerTimeUtc { get; init; }
    /// <summary>Current AppUserCredential.AccessVersion; when it differs from the cached snapshot the app re-downloads access/me. Null from older servers.</summary>
    public int? AccessVersion { get; init; }
}

// ------------------------------- Settings / Company / App update -------------------------------

public sealed record SettingsResponse
{
    public long Version { get; init; }
    public DateTime GeneratedUtc { get; init; }
    /// <summary>Effective values for the calling employee (global -> department -> employee overrides applied).</summary>
    public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>();
    public bool NotModified { get; init; }
}

public sealed record CompanyProfileDto
{
    public string CompanyName { get; init; } = "";
    public string? CompanyNameHindi { get; init; }
    public string? Tagline { get; init; }
    public string? Address { get; init; }
    public string? Phone { get; init; }
    public string? Email { get; init; }
    public string? Website { get; init; }
    public string? SupportContact { get; init; }
    public string? LogoSha256 { get; init; }
    public DateTime UpdatedUtc { get; init; }
}

public sealed record AppReleaseDto
{
    public int ReleaseId { get; init; }
    public string Platform { get; init; } = "android";
    public string VersionName { get; init; } = "";
    public int VersionCode { get; init; }
    public int MinSupportedVersionCode { get; init; }
    public bool Mandatory { get; init; }
    public string? ReleaseNotes { get; init; }
    public string? ReleaseNotesHindi { get; init; }
    public long FileSizeBytes { get; init; }
    public string Sha256 { get; init; } = "";
    public string DownloadPath { get; init; } = "";
    public DateTime PublishedUtc { get; init; }
}

public sealed record LatestAppResponse
{
    public bool UpdateAvailable { get; init; }
    /// <summary>True when the installed build is below MinSupportedVersionCode or the release is mandatory.</summary>
    public bool UpdateRequired { get; init; }
    public AppReleaseDto? Release { get; init; }
}

// ------------------------------- Live tracking / timeline (admin & API) -------------------------------

public sealed record LiveLocationDto
{
    public int EmployeeId { get; init; }
    public string EmployeeCode { get; init; } = "";
    public string FullName { get; init; } = "";
    public string? Department { get; init; }
    public bool OnDuty { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public double? AccuracyMeters { get; init; }
    public DateTime? LastFixUtc { get; init; }
    public DateTime? LastServerContactUtc { get; init; }
    public int? BatteryPercent { get; init; }
    public bool? IsCharging { get; init; }
    public LiveTrackingStatus Status { get; init; }
    public int? AgeSeconds { get; init; }
    public bool MockSignal { get; init; }
}

public sealed record RoutePointDto
{
    public Guid GpsEventId { get; init; }
    public double Latitude { get; init; }
    public double Longitude { get; init; }
    public double? AccuracyMeters { get; init; }
    public double? SpeedMps { get; init; }
    public double? HeadingDegrees { get; init; }
    public DateTime CaptureUtc { get; init; }
    public int? BatteryPercent { get; init; }
    public bool MockSignal { get; init; }
    /// <summary>Index of the continuous segment. A new segment starts after a GPS gap; never draw a line across segments.</summary>
    public int Segment { get; init; }
}

public sealed record RouteResponse
{
    public int EmployeeId { get; init; }
    public DateTime FromUtc { get; init; }
    public DateTime ToUtc { get; init; }
    public IReadOnlyList<RoutePointDto> Points { get; init; } = Array.Empty<RoutePointDto>();
    public IReadOnlyList<RouteGapDto> Gaps { get; init; } = Array.Empty<RouteGapDto>();
    public IReadOnlyList<RouteStopDto> Stops { get; init; } = Array.Empty<RouteStopDto>();
    /// <summary>Sum of distances within continuous segments only (GPS-derived; NOT odometer distance).</summary>
    public double GpsDistanceKm { get; init; }
}

public sealed record RouteGapDto
{
    public DateTime FromUtc { get; init; }
    public DateTime ToUtc { get; init; }
    public int Minutes { get; init; }
    public string? Reason { get; init; }  // diagnostic event type if one was recorded in the gap
}

public sealed record RouteStopDto
{
    public double Latitude { get; init; }
    public double Longitude { get; init; }
    public DateTime FromUtc { get; init; }
    public DateTime ToUtc { get; init; }
    public int Minutes { get; init; }
}

public sealed record ActivityEventDto
{
    public long ActivityId { get; init; }
    public int EmployeeId { get; init; }
    public ActivityType Type { get; init; }
    public DateTime OccurredUtc { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public OwnerType? ReferenceType { get; init; }
    public Guid? ReferenceId { get; init; }
    public string Summary { get; init; } = "";
    public VerificationStatus? Status { get; init; }
    public int EvidenceCount { get; init; }
}

public sealed record NotificationDto
{
    public long NotificationId { get; init; }
    public string Title { get; init; } = "";
    public string Body { get; init; } = "";
    public DateTime CreatedUtc { get; init; }
    public bool IsRead { get; init; }
    public string? Category { get; init; }
}
