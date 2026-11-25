using Orient.Domain;

namespace Orient.Contracts;

// ------------------------- Device security, connectivity, GPS integrity, audit (design §2, §3) -------------------------
// Every event carries a device-generated EventId (idempotency key). Employee and device come from the token.
// Coordinates are only sent when a real fix exists; causes are never claimed without evidence.

public sealed record ConnectivityEventDto
{
    public Guid EventId { get; init; }
    /// <summary>Orient.Domain.ConnectivityEventTypes value.</summary>
    public string EventType { get; init; } = "";
    public Guid? DutySessionId { get; init; }
    public DateTime DeviceTimeUtc { get; init; }
    public string? NetworkType { get; init; }
    public bool InternetAvailable { get; init; }
    public int? SyncPendingCount { get; init; }
    public string? Diagnostic { get; init; }
    public int? BatteryPercent { get; init; }
    public string? AppVersion { get; init; }
}

public sealed record GpsIntegrityEventDto
{
    public Guid EventId { get; init; }
    /// <summary>Orient.Domain.GpsIntegrityEventTypes value.</summary>
    public string EventType { get; init; } = "";
    public GpsIntegrityCause Cause { get; init; } = GpsIntegrityCause.Unknown;
    public Guid? DutySessionId { get; init; }
    public DateTime DeviceTimeUtc { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public double? AccuracyMeters { get; init; }
    public LocationIntegrityRisk? RiskLevel { get; init; }
    /// <summary>Comma-separated reason codes (max 200 chars).</summary>
    public string? ReasonCodes { get; init; }
    public int? BatteryPercent { get; init; }
    public string? AppVersion { get; init; }
}

public sealed record DeviceSecurityEventDto
{
    public Guid EventId { get; init; }
    /// <summary>Orient.Domain.DeviceSecurityEventTypes value.</summary>
    public string EventType { get; init; } = "";
    public string? Details { get; init; }
    public AlertSeverity Severity { get; init; } = AlertSeverity.Info;
    public Guid? DutySessionId { get; init; }
    public DateTime DeviceTimeUtc { get; init; }
    public int? BatteryPercent { get; init; }
    public string? AppVersion { get; init; }
}

/// <summary>POST security/device-events.</summary>
public sealed record DeviceEventsRequest
{
    public IReadOnlyList<ConnectivityEventDto> Connectivity { get; init; } = Array.Empty<ConnectivityEventDto>();
    public IReadOnlyList<GpsIntegrityEventDto> GpsIntegrity { get; init; } = Array.Empty<GpsIntegrityEventDto>();
    public IReadOnlyList<DeviceSecurityEventDto> Device { get; init; } = Array.Empty<DeviceSecurityEventDto>();
}

/// <summary>Device-side audit event (AppAuditEvent). Never contains passwords, tokens, PINs, biometric data or slip contents.</summary>
public sealed record AuditEventDto
{
    /// <summary>AppAuditEvent.EventUUID (idempotency key).</summary>
    public Guid EventId { get; init; }
    public string ModuleName { get; init; } = "";
    public string ActionName { get; init; } = "";
    public string? EntityType { get; init; }
    public string? EntityId { get; init; }
    /// <summary>Orient.Domain.AuditEventCategory value.</summary>
    public string EventCategory { get; init; } = AuditEventCategory.Device;
    public AuditEventSeverity EventSeverity { get; init; } = AuditEventSeverity.Info;
    /// <summary>Orient.Domain.AuditEventResult value.</summary>
    public string EventResult { get; init; } = AuditEventResult.Success;
    public DateTime DeviceEventTimeUtc { get; init; }
    public bool OfflineEventFlag { get; init; }
    public Guid? SessionId { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public double? AccuracyMeters { get; init; }
    /// <summary>Optional JSON object with extra details (redacted by the server before storage).</summary>
    public string? AdditionalMetadata { get; init; }
    public string? CorrelationId { get; init; }
    public string? AppVersion { get; init; }
    public string? OsVersion { get; init; }
}

/// <summary>POST security/audit-events.</summary>
public sealed record AuditEventsRequest
{
    public IReadOnlyList<AuditEventDto> Events { get; init; } = Array.Empty<AuditEventDto>();
}

public sealed record EventIngestItemResult
{
    public Guid EventId { get; init; }
    /// <summary>Orient.Domain.IngestOutcomes value: accepted | duplicate | rejected.</summary>
    public string Outcome { get; init; } = "";
    /// <summary>Reason code when rejected (e.g. VALIDATION_FAILED).</summary>
    public string? Code { get; init; }
    public string? Message { get; init; }
}

/// <summary>Response of device-events / audit-events. Accepted and duplicate ids may be marked synced by the app.</summary>
public sealed record EventIngestResponse
{
    public IReadOnlyList<EventIngestItemResult> Items { get; init; } = Array.Empty<EventIngestItemResult>();
    public int Accepted { get; init; }
    public int Duplicates { get; init; }
    public int Rejected { get; init; }
    public DateTime ServerTimeUtc { get; init; }
}

/// <summary>GET security/status — monitoring requirements for the calling device.</summary>
public sealed record SecurityStatusResponse
{
    public bool GpsIntegrityCheckEnabled { get; init; }
    public bool DetectMockLocation { get; init; }
    public bool DetectConnectivityLoss { get; init; }
    public int LocationAccuracyThreshold { get; init; }
    public bool DeviceIntegrityCheckEnabled { get; init; }
    public bool DeviceIntegrityRequired { get; init; }
    public DeviceStatus DeviceStatus { get; init; }
    public int AccessVersion { get; init; }
    public DateTime ServerTimeUtc { get; init; }
}

/// <summary>GET security/alerts row (AppAlert with security types).</summary>
public sealed record SecurityAlertDto
{
    public long AlertId { get; init; }
    public AlertType AlertType { get; init; }
    public AlertSeverity Severity { get; init; }
    public AlertStatus Status { get; init; }
    public string Title { get; init; } = "";
    public string? Message { get; init; }
    /// <summary>States the nature (Orient.Domain.SecurityAlertNature) — never an unproven cause.</summary>
    public string? Details { get; init; }
    public int? EmployeeId { get; init; }
    public string? EmployeeCode { get; init; }
    public string? EmployeeName { get; init; }
    public DateTime FirstSeenUtc { get; init; }
    public DateTime LastSeenUtc { get; init; }
    public int OccurrenceCount { get; init; }
}

/// <summary>POST security/alerts/{id}/resolve (writes AppAlertResolution).</summary>
public sealed record ResolveAlertRequest
{
    public AlertStatus ToStatus { get; init; } = AlertStatus.Resolved;
    public string Remarks { get; init; } = "";
}
