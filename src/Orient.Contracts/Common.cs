using Orient.Domain;

namespace Orient.Contracts;

/// <summary>Location fix as captured on the device. Never fabricated: if no fix is available the whole object is null.</summary>
public sealed record GeoFix
{
    public double Latitude { get; init; }
    public double Longitude { get; init; }
    public double? AccuracyMeters { get; init; }
    public double? AltitudeMeters { get; init; }
    public double? SpeedMps { get; init; }
    public double? HeadingDegrees { get; init; }
    /// <summary>Time of the fix reported by the location provider (GNSS-derived where available).</summary>
    public DateTime FixTimeUtc { get; init; }
    public string? Provider { get; init; }           // gps | network | fused
    public bool IsMock { get; init; }                // Android Location.isMock / isFromMockProvider
}

/// <summary>Device integrity signals. These are risk signals only, never proof of fraud.</summary>
public sealed record DeviceSignals
{
    public bool MockLocationAppDetected { get; init; }
    public bool DeveloperOptionsEnabled { get; init; }
    public bool RootIndicators { get; init; }
    public bool IsEmulator { get; init; }
    public bool AutoTimeEnabled { get; init; } = true;
    public int? BatteryPercent { get; init; }
    public bool? IsCharging { get; init; }
    public string? NetworkType { get; init; }
}

/// <summary>Evidence declared by a transaction. The binary is uploaded separately via PUT evidence/{EvidenceId}.</summary>
public sealed record EvidenceRef
{
    public Guid EvidenceId { get; init; }
    public EvidenceKind Kind { get; init; }
    /// <summary>Lower-case hex SHA-256 of the exact bytes that will be uploaded.</summary>
    public string Sha256 { get; init; } = "";
    public long SizeBytes { get; init; }
    public string ContentType { get; init; } = "image/jpeg";
    public DateTime CapturedUtc { get; init; }
    /// <summary>On-device quality checks (0..1). Null when not evaluated.</summary>
    public double? SharpnessScore { get; init; }
    public double? BrightnessScore { get; init; }
    public int? FacesDetected { get; init; }
    public bool? LivenessPassed { get; init; }
    /// <summary>True when an auto-capture flow (e.g. fuel selfie) fell back to the manual shutter button.</summary>
    public bool? ManualCapture { get; init; }
}

/// <summary>Standard server response to every idempotent submit.</summary>
public sealed record SubmitResult
{
    public Guid Id { get; init; }
    public bool AlreadyExisted { get; init; }
    public VerificationStatus Status { get; init; }
    public DateTime ServerReceivedUtc { get; init; }
    /// <summary>Evidence ids declared by the transaction that the server has not yet received.</summary>
    public IReadOnlyList<Guid> MissingEvidenceIds { get; init; } = Array.Empty<Guid>();
    /// <summary>Non-blocking validation warnings (localisable codes), e.g. "GEOFENCE_OUTSIDE".</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

/// <summary>Supervisor / admin decision on a flagged record.</summary>
public sealed record ReviewDecisionRequest
{
    public VerificationStatus Decision { get; init; }   // Verified or Rejected (or Flagged to re-open)
    public string Remarks { get; init; } = "";
}

public sealed record PagedResult<T>
{
    public IReadOnlyList<T> Items { get; init; } = Array.Empty<T>();
    public int Total { get; init; }
    public int Page { get; init; }
    public int PageSize { get; init; }
}

/// <summary>Stable machine-readable error codes returned in ProblemDetails.extensions["code"].</summary>
public static class ErrorCodes
{
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string InvalidCredentials = "INVALID_CREDENTIALS";
    public const string AccountLocked = "ACCOUNT_LOCKED";
    public const string AccountInactive = "ACCOUNT_INACTIVE";
    public const string DeviceRevoked = "DEVICE_REVOKED";
    public const string DevicePending = "DEVICE_PENDING_APPROVAL";
    public const string DeviceLimit = "DEVICE_LIMIT_REACHED";
    public const string MustChangePassword = "MUST_CHANGE_PASSWORD";
    public const string PasswordPolicy = "PASSWORD_POLICY";
    public const string TokenInvalid = "TOKEN_INVALID";
    public const string TokenReuse = "TOKEN_REUSE_DETECTED";
    public const string Forbidden = "FORBIDDEN";
    public const string NotFound = "NOT_FOUND";
    public const string Conflict = "CONFLICT";
    public const string DutyAlreadyActive = "DUTY_ALREADY_ACTIVE";
    public const string NoActiveDuty = "NO_ACTIVE_DUTY";
    public const string MockLocationBlocked = "MOCK_LOCATION_BLOCKED";
    public const string EvidenceHashMismatch = "EVIDENCE_HASH_MISMATCH";
    public const string EvidenceInvalidFile = "EVIDENCE_INVALID_FILE";
    public const string EvidenceTooLarge = "EVIDENCE_TOO_LARGE";
    public const string EvidenceUnknown = "EVIDENCE_NOT_DECLARED";
    public const string RateLimited = "RATE_LIMITED";
    public const string DatabaseUnavailable = "DATABASE_UNAVAILABLE";
    public const string ServerError = "SERVER_ERROR";
}
