using Orient.Domain;

namespace Orient.Contracts;

// --------------------------------- Salary slips (ENTERPRISE_MODULES_DESIGN Â§5) ---------------------------------
// The employee is always taken from the token. Submitted verification values are never logged or audited.

/// <summary>POST salary-slips/verify. Dates are local dates (date part only).</summary>
public sealed record SalarySlipVerifyRequest
{
    public string CardNumber { get; init; } = "";
    [System.Text.Json.Serialization.JsonConverter(typeof(LocalDateJsonConverter))]
    public DateTime DateOfBirth { get; init; }
    [System.Text.Json.Serialization.JsonConverter(typeof(LocalDateJsonConverter))]
    public DateTime DateOfJoining { get; init; }
}

public sealed record SalarySlipVerifyResponse
{
    public bool Verified { get; init; }
    /// <summary>Opaque grant to send in the X-SalarySlip-Grant header. Only when Verified.</summary>
    public string? Grant { get; init; }
    public DateTime? ExpiresUtc { get; init; }
    /// <summary>Generic message on failure ("The details do not match our records.").</summary>
    public string? Message { get; init; }
    /// <summary>Set when verification is locked after too many failures.</summary>
    public DateTime? LockedUntilUtc { get; init; }
}

public sealed record SalarySlipDto
{
    public int SalarySlipId { get; init; }
    public int SalaryYear { get; init; }
    public int SalaryMonth { get; init; }
    public SalarySlipFileStatus FileStatus { get; init; }
    public long SizeBytes { get; init; }
    public DateTime UploadedUtc { get; init; }
}

/// <summary>GET salary-slips (newest first, Available only, last SalarySlipHistoryMonths months).</summary>
public sealed record SalarySlipListResponse
{
    public IReadOnlyList<SalarySlipDto> Items { get; init; } = Array.Empty<SalarySlipDto>();
    public int HistoryMonths { get; init; }
    /// <summary>SalarySlipDownloadEnabled AND caller holds salaryslip.download.</summary>
    public bool CanDownload { get; init; }
    public bool OfflineCacheEnabled { get; init; }
    public DateTime ServerTimeUtc { get; init; }
}

/// <summary>Values for the disposition query parameter of GET salary-slips/{id}/pdf.</summary>
public static class SalarySlipDisposition
{
    public const string Inline = "inline";
    public const string Attachment = "attachment";
}
