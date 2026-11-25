namespace Orient.Contracts;

// Option B photo offload — contracts shared between the API and the office archive agent.
// The agent authenticates with the ArchiveAgent API key (header), never a user token.

/// <summary>One evidence file the office agent has not yet archived (GET archive/pending).</summary>
public sealed record ArchivePendingItem
{
    public Guid EvidenceId { get; init; }
    /// <summary>Opaque cursor; pass the largest value back as afterRowNo to page forward.</summary>
    public long RowNo { get; init; }
    /// <summary>Relative path in the server evidence store, e.g. "2026/01/Selfie/ab….jpg". The agent mirrors this layout.</summary>
    public string StoragePath { get; init; } = "";
    /// <summary>Lower-case hex SHA-256 of the stored bytes; the agent MUST re-verify this before confirming.</summary>
    public string Sha256 { get; init; } = "";
    public long SizeBytes { get; init; }
    public string ContentType { get; init; } = "application/octet-stream";
    public int Kind { get; init; }
    public DateTime CapturedUtc { get; init; }
}

public sealed record ArchivePendingResponse
{
    public IReadOnlyList<ArchivePendingItem> Items { get; init; } = Array.Empty<ArchivePendingItem>();
    /// <summary>The afterRowNo to pass on the next call; null when there is no more.</summary>
    public long? NextAfterRowNo { get; init; }
}

/// <summary>Agent → server: "I have a checksum-verified copy of these." Only a matching Sha256 is accepted.</summary>
public sealed record ArchiveConfirmRequest
{
    public IReadOnlyList<ArchiveConfirmItem> Items { get; init; } = Array.Empty<ArchiveConfirmItem>();
    /// <summary>Free-form agent identifier recorded against the evidence (e.g. "office-pc-01"). Optional.</summary>
    public string? AgentId { get; init; }
}

public sealed record ArchiveConfirmItem
{
    public Guid EvidenceId { get; init; }
    public string Sha256 { get; init; } = "";
}

public sealed record ArchiveConfirmResponse
{
    public int Accepted { get; init; }
    public int Rejected { get; init; }
    public IReadOnlyList<ArchiveConfirmRejection> Rejections { get; init; } = Array.Empty<ArchiveConfirmRejection>();
}

public sealed record ArchiveConfirmRejection
{
    public Guid EvidenceId { get; init; }
    public string Reason { get; init; } = "";
}

/// <summary>One offloaded file an admin asked to see again; the agent must push it back (PUT archive/restore/{id}).</summary>
public sealed record ArchiveRestoreItem
{
    public Guid EvidenceId { get; init; }
    public string StoragePath { get; init; } = "";
    public string Sha256 { get; init; } = "";
    public string ContentType { get; init; } = "application/octet-stream";
    public DateTime? RestoreRequestedUtc { get; init; }
}

public sealed record ArchiveRestoreResponse
{
    public IReadOnlyList<ArchiveRestoreItem> Items { get; init; } = Array.Empty<ArchiveRestoreItem>();
}

public sealed record ArchiveRestoreResult
{
    public bool Restored { get; init; }
    public string Reason { get; init; } = "";
}
