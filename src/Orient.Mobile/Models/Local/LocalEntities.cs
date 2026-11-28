using Orient.Domain;
using SQLite;

namespace Orient.Mobile.Models.Local;

// All tables live in the SQLCipher-encrypted database (Data/LocalDatabase). Times are UTC.

/// <summary>Single row (Id = 1) holding the signed-in session.</summary>
[Table("LocalSession")]
public sealed class LocalSession
{
    [PrimaryKey] public int Id { get; set; } = 1;
    public int EmployeeId { get; set; }
    public string EmployeeCode { get; set; } = "";
    /// <summary>Access token, AES-GCM encrypted with the token key (base64).</summary>
    public string? AccessTokenEnc { get; set; }
    public DateTime AccessTokenExpiresUtc { get; set; }
    /// <summary>Refresh token, AES-GCM encrypted with the token key (base64).</summary>
    public string? RefreshTokenEnc { get; set; }
    public DateTime RefreshTokenExpiresUtc { get; set; }
    /// <summary>EmployeeProfileDto as JSON.</summary>
    public string ProfileJson { get; set; } = "{}";
    public DateTime OfflineUntilUtc { get; set; }
    /// <summary>PBKDF2-SHA256 verifier of the password (never the password).</summary>
    public string? PasswordVerifier { get; set; }
    /// <summary>PBKDF2-SHA256 verifier of the optional quick-unlock PIN.</summary>
    public string? PinVerifier { get; set; }
    public bool BiometricEnabled { get; set; }
    public bool MustChangePassword { get; set; }
    public int FailedUnlockAttempts { get; set; }
    public DeviceStatus DeviceStatus { get; set; }
    public DateTime LastOnlineLoginUtc { get; set; }
    public DateTime? ServerClockOffsetCheckedUtc { get; set; }
    public double ServerClockOffsetSeconds { get; set; }
    // Trusted-clock anchor for the offline-unlock window (security review L-09, Core/TrustedClock.cs)
    public DateTime ClockAnchorServerUtc { get; set; }
    public long ClockAnchorElapsedMs { get; set; }
    public long ClockAnchorBootId { get; set; }
    public DateTime ClockHighWaterUtc { get; set; }
}

[Table("LocalSettings")]
public sealed class LocalSetting
{
    [PrimaryKey] public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public long Version { get; set; }
    public DateTime DownloadedUtc { get; set; }
}

[Table("LocalCompanyProfile")]
public sealed class LocalCompanyProfile
{
    [PrimaryKey] public int Id { get; set; } = 1;
    public string Json { get; set; } = "{}";
    public string? LogoPath { get; set; }
    public string? LogoSha256 { get; set; }
    public DateTime DownloadedUtc { get; set; }
}

/// <summary>Durable outbox row (ARCHITECTURE §6). Never deleted while not server-confirmed.</summary>
[Table("OutboxItem")]
public sealed class OutboxItem
{
    [PrimaryKey] public Guid Id { get; set; }
    /// <summary>Business owner id (AttendanceId, DutySessionId, VisitId, FuelTransactionId).</summary>
    [Indexed] public Guid OwnerId { get; set; }
    public OwnerType OwnerType { get; set; }
    public string Operation { get; set; } = "";
    public string PayloadJson { get; set; } = "";
    [Indexed(Name = "IX_Outbox_Status_Next", Order = 1)] public SyncStatus Status { get; set; }
    [Indexed(Name = "IX_Outbox_Status_Next", Order = 2)] public DateTime NextAttemptUtc { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public string? LastErrorCode { get; set; }
    public bool PermanentError { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? LastAttemptUtc { get; set; }
    public DateTime? ServerReceivedUtc { get; set; }
    public VerificationStatus? ServerStatus { get; set; }
    public RiskLevel? Risk { get; set; }
    public string? ServerRemarks { get; set; }
    /// <summary>Ordering: operations of the same owner must go in sequence (create → check-in → activity → check-out).</summary>
    public long Sequence { get; set; }
    public string? DisplayTitle { get; set; }
}

public static class OutboxOperations
{
    public const string AttendanceSubmit = "AttendanceSubmit";
    public const string DutyStart = "DutyStart";
    public const string DutyEnd = "DutyEnd";
    public const string VisitCreate = "VisitCreate";
    public const string VisitCheckIn = "VisitCheckIn";
    public const string VisitActivity = "VisitActivity";
    public const string VisitCheckOut = "VisitCheckOut";
    public const string FuelSubmit = "FuelSubmit";
    /// <summary>Deferred receipt for an existing fuel entry; same owner id, always synced after FuelSubmit.</summary>
    public const string FuelAttachReceipt = "FuelAttachReceipt";
}

[Table("LocalEvidence")]
public sealed class LocalEvidence
{
    [PrimaryKey] public Guid EvidenceId { get; set; }
    public OwnerType OwnerType { get; set; }
    [Indexed] public Guid OwnerId { get; set; }
    public EvidenceKind Kind { get; set; }
    public string EncryptedPath { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long SizeBytes { get; set; }
    public string ContentType { get; set; } = "image/jpeg";
    public DateTime CapturedUtc { get; set; }
    [Indexed] public bool Uploaded { get; set; }
    public DateTime? UploadedUtc { get; set; }
    public int UploadAttempts { get; set; }
    public string? LastError { get; set; }
}

[Table("LocalGpsPoint")]
public sealed class LocalGpsPoint
{
    [PrimaryKey] public Guid GpsEventId { get; set; }
    public Guid? DutySessionId { get; set; }
    public TrackingEventType EventType { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public double? AccuracyMeters { get; set; }
    public double? SpeedMps { get; set; }
    public double? HeadingDegrees { get; set; }
    public double? AltitudeMeters { get; set; }
    [Indexed(Name = "IX_Gps_Synced_Time", Order = 2)] public DateTime DeviceCaptureTimeUtc { get; set; }
    public DateTime? FixTimeUtc { get; set; }
    public int? BatteryPercent { get; set; }
    public bool? IsCharging { get; set; }
    public string? Provider { get; set; }
    public bool MockLocationSignal { get; set; }
    public long TrackingSettingsVersion { get; set; }
    [Indexed(Name = "IX_Gps_Synced_Time", Order = 1)] public bool Synced { get; set; }
    public Guid? UploadBatchId { get; set; }
    public bool Rejected { get; set; }
}

[Table("LocalDutySession")]
public sealed class LocalDutySession
{
    [PrimaryKey] public Guid DutySessionId { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime? EndUtc { get; set; }
    public string? EndReason { get; set; }
    public DutyStatus Status { get; set; }
    public int TrackingIntervalSeconds { get; set; }
    public long SettingsVersion { get; set; }
    public DateTime? LastFixUtc { get; set; }
    public SyncStatus SyncStatus { get; set; }
}

[Table("LocalVisit")]
public sealed class LocalVisit
{
    [PrimaryKey] public Guid VisitId { get; set; }
    public Guid? AssignmentId { get; set; }
    public int VisitTypeId { get; set; }
    public string VisitTypeName { get; set; } = "";
    public int? VisitPurposeId { get; set; }
    public string PartyName { get; set; } = "";
    public string? ContactPerson { get; set; }
    public string? ContactPhone { get; set; }
    public string? Purpose { get; set; }
    public string? PlannedLocationText { get; set; }
    public double? PlannedLatitude { get; set; }
    public double? PlannedLongitude { get; set; }
    public VisitStatus Status { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? CheckInUtc { get; set; }
    public DateTime? CheckOutUtc { get; set; }
    public VisitOutcome? Outcome { get; set; }
    public int ActivityCount { get; set; }
    [Indexed] public SyncStatus SyncStatus { get; set; }
    public RiskLevel? Risk { get; set; }
    /// <summary>True when the row came from GET visits/mine (server history) rather than created on this device.</summary>
    public bool FromServer { get; set; }
}

[Table("LocalAssignment")]
public sealed class LocalAssignment
{
    [PrimaryKey] public Guid AssignmentId { get; set; }
    public string Json { get; set; } = "{}";
    public DateTime PlannedDateLocal { get; set; }
    public VisitStatus Status { get; set; }
    public Guid? StartedVisitId { get; set; }
    public DateTime DownloadedUtc { get; set; }
}

[Table("LocalFuel")]
public sealed class LocalFuel
{
    [PrimaryKey] public Guid FuelTransactionId { get; set; }
    public string VehicleNumber { get; set; } = "";
    public int? VehicleId { get; set; }
    public FuelType FuelType { get; set; }
    public decimal Rate { get; set; }
    public decimal Quantity { get; set; }
    public decimal Amount { get; set; }
    public long OdometerKm { get; set; }
    public string? FuelStationName { get; set; }
    public bool ReceiptDeferred { get; set; }
    /// <summary>Set when a deferred receipt was attached on this device (FuelAttachReceipt queued).</summary>
    public DateTime? ReceiptAttachedUtc { get; set; }
    /// <summary>Server deadline for the deferred receipt (FuelTransactionDto.ReceiptDueUtc); null = compute locally.</summary>
    public DateTime? ReceiptDueUtc { get; set; }
    public DateTime DeviceCaptureTimeUtc { get; set; }
    [Indexed] public SyncStatus SyncStatus { get; set; }
    public RiskLevel? Risk { get; set; }
    public string? FlagsText { get; set; }
    public bool FromServer { get; set; }
}

[Table("LocalAttendance")]
public sealed class LocalAttendance
{
    [PrimaryKey] public Guid AttendanceId { get; set; }
    public AttendanceType AttendanceType { get; set; }
    public AttendanceCategory Category { get; set; }
    public string? ReportingLocationName { get; set; }
    public DateTime DeviceCaptureTimeUtc { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public double? AccuracyMeters { get; set; }
    public double? DistanceFromLocationMeters { get; set; }
    [Indexed] public SyncStatus SyncStatus { get; set; }
    public RiskLevel? Risk { get; set; }
    public string? FlagsText { get; set; }
    public bool FromServer { get; set; }
}

[Table("LocalVehicle")]
public sealed class LocalVehicle
{
    [PrimaryKey] public int VehicleId { get; set; }
    public string RegistrationNumber { get; set; } = "";
    [Indexed] public string RegistrationNormalized { get; set; } = "";
    public string? MakeModel { get; set; }
    /// <summary>Primary / default fuel type.</summary>
    public FuelType FuelType { get; set; }
    /// <summary>Bit set of allowed fuel types (FuelTypeSet: Petrol=1, Diesel=2, CNG=4); 0 = legacy, treat as <see cref="FuelType"/> only.</summary>
    public byte AllowedFuelTypes { get; set; }
    public decimal? TankCapacity { get; set; }
    public long? LastOdometerKm { get; set; }
    public DateTime DownloadedUtc { get; set; }
}

/// <summary>Cached master lists (visit types, purposes) as JSON keyed by name.</summary>
[Table("LocalMasters")]
public sealed class LocalMasters
{
    [PrimaryKey] public string Name { get; set; } = "";
    public string Json { get; set; } = "[]";
    public DateTime DownloadedUtc { get; set; }
}

[Table("LocalNotification")]
public sealed class LocalNotification
{
    [PrimaryKey] public long NotificationId { get; set; }
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public bool IsRead { get; set; }
    public string? Category { get; set; }
}

[Table("SyncLog")]
public sealed class SyncLog
{
    [PrimaryKey, AutoIncrement] public long Id { get; set; }
    [Indexed] public DateTime TimestampUtc { get; set; }
    public string Trigger { get; set; } = "";
    public bool Success { get; set; }
    public int ItemsUploaded { get; set; }
    public int EvidenceUploaded { get; set; }
    public int GpsUploaded { get; set; }
    public string? Error { get; set; }
}

// ------------------------------------------------ Enterprise modules ------------------------------------------------

/// <summary>Single row (Id = 1): the permission snapshot from GET access/me (design §1.5), encrypted with the DB.</summary>
[Table("LocalAccessSnapshot")]
public sealed class LocalAccessSnapshot
{
    [PrimaryKey] public int Id { get; set; } = 1;
    public int EmployeeId { get; set; }
    public int AccessVersion { get; set; }
    public string PermissionsJson { get; set; } = "[]";
    public string MenuJson { get; set; } = "[]";
    public string DataScope { get; set; } = "self";
    public string? PermissionsHash { get; set; }
    public DateTime ValidUntilUtc { get; set; }
    public DateTime ServerTimeUtc { get; set; }
    public DateTime DownloadedUtc { get; set; }
    /// <summary>The server has no access/me endpoint (404): classic menu, server-side enforcement only.</summary>
    public bool LegacyServer { get; set; }
}

/// <summary>A leave request of the employee: created on this phone (outbox) and/or downloaded from leave/mine.</summary>
[Table("LocalLeave")]
public sealed class LocalLeave
{
    [PrimaryKey] public Guid LeaveRequestId { get; set; }
    public LeaveKind Kind { get; set; }
    public int LeaveTypeId { get; set; }
    public string LeaveTypeName { get; set; } = "";
    public int PurposeId { get; set; }
    public string PurposeName { get; set; } = "";
    public MarriageFor? MarriageFor { get; set; }
    public DateTime FromDateLocal { get; set; }
    public DateTime ToDateLocal { get; set; }
    public string? FromTimeLocal { get; set; }
    public string? ToTimeLocal { get; set; }
    public int? DurationMinutes { get; set; }
    public decimal? DayCount { get; set; }
    public string Remarks { get; set; } = "";
    /// <summary>Server status; null until the server accepted the request.</summary>
    public LeaveStatus? ServerStatus { get; set; }
    /// <summary>LeaveRequestDto JSON from the server (approvals, attachments, CanWithdraw/CanRespond).</summary>
    public string? ServerJson { get; set; }
    public bool AttachmentRequired { get; set; }
    public bool HasLocalAttachment { get; set; }
    [Indexed] public DateTime CreatedUtc { get; set; }
    public DateTime? ServerUpdatedUtc { get; set; }
}

/// <summary>Encrypted local copy of a leave attachment until it is uploaded (then the file is deleted).</summary>
[Table("LocalLeaveAttachment")]
public sealed class LocalLeaveAttachment
{
    [PrimaryKey] public Guid AttachmentId { get; set; }
    [Indexed] public Guid LeaveRequestId { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public string EncryptedPath { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long SizeBytes { get; set; }
    public bool Uploaded { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>Cached inbox message (broadcasts/inbox) with local read / acknowledgement state.</summary>
[Table("LocalBroadcast")]
public sealed class LocalBroadcast
{
    [PrimaryKey] public Guid BroadcastId { get; set; }
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string CategoryCode { get; set; } = "";
    public string CategoryName { get; set; } = "";
    public string? CategoryNameHi { get; set; }
    public BroadcastPriority Priority { get; set; }
    public bool RequireAck { get; set; }
    public string? SenderName { get; set; }
    [Indexed] public DateTime SentUtc { get; set; }
    public DateTime? ExpiresUtc { get; set; }
    public bool HasAttachment { get; set; }
    public string? AttachmentContentType { get; set; }
    /// <summary>Read time (device) — set locally when opened, or from the server.</summary>
    public DateTime? ReadUtc { get; set; }
    public DateTime? AckUtc { get; set; }
    /// <summary>A local notification was already shown for this message.</summary>
    public bool Notified { get; set; }
    public DateTime ReceivedUtc { get; set; }
}

/// <summary>
/// Durable queue of device-side security / connectivity / GPS-integrity / audit events (design §2, §3). Uploaded in
/// batches; accepted/duplicate ⇒ Synced; rejected rows stay visible with the reason. Never silently dropped.
/// </summary>
[Table("LocalSecurityEvent")]
public sealed class LocalSecurityEvent
{
    [PrimaryKey] public Guid EventId { get; set; }
    /// <summary>SecurityEventKinds value.</summary>
    [Indexed] public string Kind { get; set; } = "";
    public string PayloadJson { get; set; } = "";
    [Indexed] public Orient.Mobile.Core.Enterprise.QueuedEventStatus Status { get; set; }
    public DateTime CreatedUtc { get; set; }
    public int Attempts { get; set; }
    public DateTime NextAttemptUtc { get; set; }
    public string? LastError { get; set; }
    public string? RejectCode { get; set; }
    public string? RejectMessage { get; set; }
    /// <summary>Short text for the Pending Uploads screen (event type / module.action).</summary>
    public string DisplayText { get; set; } = "";
}

public static class SecurityEventKinds
{
    public const string Connectivity = "connectivity";
    public const string GpsIntegrity = "gps";
    public const string Device = "device";
    public const string Audit = "audit";
}

/// <summary>Small key/value store for app state that must survive restarts (last sync time, last update check...).</summary>
[Table("LocalState")]
public sealed class LocalState
{
    [PrimaryKey] public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}
