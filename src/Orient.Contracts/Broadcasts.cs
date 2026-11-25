using Orient.Domain;

namespace Orient.Contracts;

// ----------------------------------- Broadcast (ENTERPRISE_MODULES_DESIGN §6) -----------------------------------

public sealed record BroadcastCategoryDto
{
    public int CategoryId { get; init; }
    public string Code { get; init; } = "";
    public string NameEn { get; init; } = "";
    public string? NameHi { get; init; }
    public BroadcastPriority DefaultPriority { get; init; } = BroadcastPriority.Normal;
    public bool IsEmergency { get; init; }
}

/// <summary>Something a sender can pick as a target (department, unit, role, group, employee).</summary>
public sealed record SelectableItemDto
{
    public int Id { get; init; }
    public string Name { get; init; } = "";
    public string? NameHi { get; init; }
    public string? Code { get; init; }
}

/// <summary>GET broadcasts/meta — only what is within the sender's scope.</summary>
public sealed record BroadcastMetaResponse
{
    public IReadOnlyList<BroadcastCategoryDto> Categories { get; init; } = Array.Empty<BroadcastCategoryDto>();
    /// <summary>Allowed values of Orient.Domain.BroadcastTargetKinds.</summary>
    public IReadOnlyList<string> AllowedTargetKinds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<SelectableItemDto> Departments { get; init; } = Array.Empty<SelectableItemDto>();
    public IReadOnlyList<SelectableItemDto> Units { get; init; } = Array.Empty<SelectableItemDto>();
    public IReadOnlyList<SelectableItemDto> Roles { get; init; } = Array.Empty<SelectableItemDto>();
    public IReadOnlyList<SelectableItemDto> Groups { get; init; } = Array.Empty<SelectableItemDto>();
    public IReadOnlyList<SelectableItemDto> Employees { get; init; } = Array.Empty<SelectableItemDto>();
    public bool CanSchedule { get; init; }
    public BroadcastPriority DefaultPriority { get; init; } = BroadcastPriority.Normal;
    public bool DefaultRequireAck { get; init; }
    public int MaxTitleLength { get; init; } = 200;
    public int MaxBodyLength { get; init; } = 4000;
}

public sealed record BroadcastTargetDto
{
    /// <summary>Orient.Domain.BroadcastTargetKinds value. "All" takes no ids.</summary>
    public string Kind { get; init; } = "";
    public IReadOnlyList<int> Ids { get; init; } = Array.Empty<int>();
}

/// <summary>POST broadcasts (idempotent by BroadcastId). Targets outside the sender's scope ⇒ 403.</summary>
public sealed record BroadcastCreateRequest
{
    public Guid BroadcastId { get; init; }
    public string Title { get; init; } = "";
    public string Body { get; init; } = "";
    public int CategoryId { get; init; }
    public BroadcastPriority Priority { get; init; } = BroadcastPriority.Normal;
    public bool RequireAck { get; init; }
    /// <summary>Null = send now (requires broadcast.schedule otherwise).</summary>
    public DateTime? ScheduledUtc { get; init; }
    public DateTime? ExpiresUtc { get; init; }
    public IReadOnlyList<BroadcastTargetDto> Targets { get; init; } = Array.Empty<BroadcastTargetDto>();
    public DateTime DeviceCreatedUtc { get; init; }
}

public sealed record BroadcastCreateResult
{
    public Guid BroadcastId { get; init; }
    public bool AlreadyExisted { get; init; }
    public BroadcastStatus Status { get; init; }
    /// <summary>Number of employees the targets resolved to (so the sender sees the real audience).</summary>
    public int ResolvedRecipientCount { get; init; }
    public DateTime? ScheduledUtc { get; init; }
    public DateTime ServerReceivedUtc { get; init; }
}

public sealed record BroadcastInboxItemDto
{
    public Guid BroadcastId { get; init; }
    public string Title { get; init; } = "";
    public string Body { get; init; } = "";
    public string CategoryCode { get; init; } = "";
    public string CategoryName { get; init; } = "";
    public string? CategoryNameHi { get; init; }
    public BroadcastPriority Priority { get; init; }
    public bool RequireAck { get; init; }
    public string? SenderName { get; init; }
    public DateTime SentUtc { get; init; }
    public DateTime? ExpiresUtc { get; init; }
    public bool HasAttachment { get; init; }
    public string? AttachmentContentType { get; init; }
    public DateTime? ReadUtc { get; init; }
    public DateTime? AcknowledgedUtc { get; init; }
}

/// <summary>GET broadcasts/inbox?since= (the server marks returned items DeliveredToApp).</summary>
public sealed record BroadcastInboxResponse
{
    public IReadOnlyList<BroadcastInboxItemDto> Items { get; init; } = Array.Empty<BroadcastInboxItemDto>();
    public int UnreadCount { get; init; }
    public DateTime ServerTimeUtc { get; init; }
}

/// <summary>POST broadcasts/{id}/read.</summary>
public sealed record BroadcastReadRequest
{
    /// <summary>Device time the message was opened.</summary>
    public DateTime ReadUtc { get; init; }
}

/// <summary>POST broadcasts/{id}/ack (idempotent by AckId).</summary>
public sealed record BroadcastAckRequest
{
    public Guid AckId { get; init; }
    public DateTime AckUtc { get; init; }
}

/// <summary>Delivery counters. Delivered = fetched by the app; provider acceptance is not delivery.</summary>
public sealed record BroadcastCountsDto
{
    public int Recipients { get; init; }
    public int AcceptedByProvider { get; init; }
    public int Delivered { get; init; }
    public int Read { get; init; }
    public int Acknowledged { get; init; }
    public int Failed { get; init; }
    public int Pending { get; init; }
}

/// <summary>GET broadcasts/sent row.</summary>
public sealed record BroadcastSentItemDto
{
    public Guid BroadcastId { get; init; }
    public string Title { get; init; } = "";
    public string CategoryName { get; init; } = "";
    public BroadcastPriority Priority { get; init; }
    public BroadcastStatus Status { get; init; }
    public bool RequireAck { get; init; }
    public string? SenderName { get; init; }
    public DateTime CreatedUtc { get; init; }
    public DateTime? ScheduledUtc { get; init; }
    public DateTime? SentUtc { get; init; }
    public DateTime? ExpiresUtc { get; init; }
    public BroadcastCountsDto Counts { get; init; } = new();
}

public sealed record BroadcastRecipientStatusDto
{
    public int EmployeeId { get; init; }
    public string EmployeeCode { get; init; } = "";
    public string FullName { get; init; } = "";
    public string? Department { get; init; }
    public BroadcastDeliveryStatus DeliveryStatus { get; init; }
    public DateTime? LastAttemptUtc { get; init; }
    public DateTime? DeliveredUtc { get; init; }
    public DateTime? ReadUtc { get; init; }
    public DateTime? AcknowledgedUtc { get; init; }
    public string? LastError { get; init; }
}

/// <summary>GET broadcasts/{id}/report.</summary>
public sealed record BroadcastReportResponse
{
    public BroadcastSentItemDto Broadcast { get; init; } = new();
    public string Body { get; init; } = "";
    public IReadOnlyList<BroadcastTargetDto> Targets { get; init; } = Array.Empty<BroadcastTargetDto>();
    public IReadOnlyList<BroadcastRecipientStatusDto> Recipients { get; init; } = Array.Empty<BroadcastRecipientStatusDto>();
}

/// <summary>POST devices/push-token. The device id comes from the authenticated session.</summary>
public sealed record PushTokenRequest
{
    public string PushToken { get; init; } = "";
    /// <summary>"fcm".</summary>
    public string Provider { get; init; } = "fcm";
}
