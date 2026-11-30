namespace Orient.Domain;

// IMPORTANT: Numeric values are persisted in SQL Server (TINYINT/SMALLINT columns) and in the
// mobile SQLite database. Never renumber an existing member; only append new ones.

/// <summary>Client-side lifecycle of an offline transaction (mobile outbox).</summary>
public enum SyncStatus : byte
{
    SavedOnDevice = 0,
    PendingUpload = 1,
    Uploading = 2,
    ReceivedByServer = 3,   // metadata + all required evidence acknowledged by server
    UnderVerification = 4,
    Verified = 5,
    Flagged = 6,
    Rejected = 7,
    UploadError = 8         // last attempt failed; will be retried (record is never deleted)
}

/// <summary>Server-side verification state of a business transaction.</summary>
public enum VerificationStatus : byte
{
    Received = 0,           // metadata received, evidence may still be missing
    UnderVerification = 1,  // all evidence present, automated checks running / queued
    Verified = 2,           // passed automated checks or approved by reviewer
    Flagged = 3,            // one or more rules raised a flag; requires human review
    Rejected = 4            // reviewer rejected
}

public enum AttendanceCategory : byte
{
    Office = 1,
    ReportingPlace = 2,
    FieldDuty = 3,
    WorkFromAnywhere = 4,
    Site = 5
}

public enum AttendanceType : byte
{
    CheckIn = 1,
    CheckOut = 2
}

public enum DutyStatus : byte
{
    Active = 1,
    Ended = 2,
    AutoClosed = 3          // closed by policy (duty window expired) or by server
}

public enum FuelType : byte
{
    Petrol = 1,   // litres
    Diesel = 2,   // litres
    CNG = 3       // kilograms
}

/// <summary>
/// The set of fuel types a vehicle is allowed to take (bit flags — distinct from the ordinal <see cref="FuelType"/>).
/// A vehicle may be bi-fuel (Petrol + CNG); Diesel is single-fuel only and never combined. Stored in
/// AppVehicleMaster.AllowedFuelTypes; the vehicle's scalar FuelType remains the primary/default type.
/// </summary>
[Flags]
public enum FuelTypeSet : byte
{
    None = 0,
    Petrol = 1,
    Diesel = 2,
    CNG = 4
}

public enum OwnerType : byte
{
    Attendance = 1,
    DutySession = 2,
    Visit = 3,
    Fuel = 4
}

public enum EvidenceKind : byte
{
    AttendanceSelfie = 1,
    DutyStartSelfie = 2,
    VisitCheckInSelfie = 10,
    VisitCheckOutPhoto = 11,
    VisitSupportingPhoto = 12,
    VisitDocument = 13,
    VisitVoiceNote = 14,
    FuelNumberPlate = 20,
    FuelOdometer = 21,
    FuelPumpDisplay = 22,
    FuelReceiptPhoto = 23,
    FuelReceiptPdf = 24,
    FuelSelfie = 25,
    /// <summary>Optional "pump before refuelling" photo — evidence only (no OCR / fraud); the "after" pump is FuelPumpDisplay.</summary>
    FuelPumpBefore = 26
}

public enum RiskLevel : byte
{
    None = 0,
    Low = 1,
    Medium = 2,
    High = 3,
    RequiresManualReview = 4
}

public enum VisitStatus : byte
{
    Pending = 1,      // planned / not started
    InProgress = 2,   // checked in
    Completed = 3,    // checked out
    Rescheduled = 4,
    Cancelled = 5,
    Missed = 6
}

public enum VisitPriority : byte
{
    Low = 1,
    Normal = 2,
    High = 3,
    Urgent = 4
}

public enum VisitOutcome : byte
{
    Successful = 1,
    PartiallyCompleted = 2,
    NotCompleted = 3,
    PartyNotAvailable = 4,
    Rescheduled = 5,
    Other = 9
}

public enum DeviceStatus : byte
{
    PendingApproval = 0,
    Approved = 1,
    Revoked = 2,
    Blocked = 3
}

/// <summary>Type of a tracking record. Location rows carry coordinates; diagnostic rows never invent coordinates.</summary>
public enum TrackingEventType : byte
{
    Location = 1,
    GpsUnavailable = 2,
    PermissionDenied = 3,
    ServiceStarted = 4,
    ServiceStopped = 5,
    MockLocationDetected = 6,
    LocationServicesOff = 7,
    LowBattery = 8
}

public enum LiveTrackingStatus : byte
{
    TrackingActive = 1,  // on duty and last fix younger than interval * fresh factor
    LocationFresh = 2,
    LocationStale = 3,
    Offline = 4,
    GpsUnavailable = 5,
    DutyEnded = 6
}

public enum AlertSeverity : byte
{
    Info = 1,
    Warning = 2,
    High = 3,
    Critical = 4
}

public enum AlertType : short
{
    GpsNotUpdating = 1,
    DeviceOfflineTooLong = 2,
    LowBattery = 3,
    GpsPermissionDisabled = 4,
    MissingAttendance = 5,
    PlannedVisitMissed = 6,
    VisitNotCheckedOut = 7,
    VisitLocationAnomaly = 8,
    FuelQuantityAnomaly = 9,
    DuplicateReceipt = 10,
    OdometerRollback = 11,
    SuspiciousImageReuse = 12,
    SyncBacklog = 13,
    FailedEvidenceUpload = 14,
    MockLocation = 15,
    AttendanceOutsideGeofence = 16,
    FuelFraudRisk = 17,
    DeviceIntegrity = 18,
    // Enterprise modules (design §3). AppAlert.AlertType CK widened to 1..30 by migration 0021.
    ConnectivityGap = 19,              // server-observed communication gap during an open duty
    GpsGapDuringDuty = 20,             // no location fix stored for GPSGapAlertMinutes during duty
    LocationPermissionRevoked = 21,    // device-reported permission change
    SuspiciousLocationJump = 22,       // server-derived location integrity risk >= Suspicious
    SalarySlipAccessFailure = 23,      // repeated denied / failed salary slip access
    PermissionEscalation = 24,         // access-control change raising sensitive permissions
    LeavePendingTooLong = 25           // leave pending longer than LeavePendingAlertHours
}

public enum AlertStatus : byte
{
    Open = 1,
    Acknowledged = 2,
    Resolved = 3,
    Dismissed = 4
}

public enum ActivityType : short
{
    Login = 1,
    Logout = 2,
    Attendance = 3,
    DutyStart = 4,
    DutyEnd = 5,
    GpsMovement = 6,
    VisitCheckIn = 7,
    VisitCheckOut = 8,
    FuelEntry = 9,
    ReceiptUpload = 10,
    Synchronization = 11,
    TrackingDiagnostic = 12
}

public enum LoginResultCode : byte
{
    Success = 0,
    InvalidCredentials = 1,
    AccountLocked = 2,
    AccountInactive = 3,
    DeviceRevoked = 4,
    DevicePendingApproval = 5,
    DeviceLimitReached = 6,
    PasswordExpired = 7,
    MustChangePassword = 8
}

public enum OcrSource : byte
{
    Device = 1,
    Server = 2,
    Manual = 3
}
