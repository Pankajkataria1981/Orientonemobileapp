using Orient.Domain;

namespace Orient.Application.Common;

/// <summary>Who is calling, from which device, with which rights. Built by the API from the validated JWT + request headers.</summary>
public sealed record CallerContext
{
    public required int EmployeeId { get; init; }
    public string EmployeeCode { get; init; } = "";
    public required Guid DeviceId { get; init; }
    public Guid SessionId { get; init; }
    public int? DepartmentId { get; init; }
    /// <summary>all | dept | team | self (claim scope_data).</summary>
    public string DataScope { get; init; } = "self";
    public IReadOnlySet<string> Permissions { get; init; } = new HashSet<string>();
    public string? IpAddress { get; init; }
    public string? UserAgent { get; init; }
    public string? AppVersion { get; init; }
    public string? CorrelationId { get; init; }
    /// <summary>Device clock at send time (X-Device-Clock-Utc header) for clock-skew analysis; null when not sent.</summary>
    public DateTime? DeviceClockUtc { get; init; }

    public bool Has(string permission) => Permissions.Contains(permission);
}

/// <summary>Minimal facts about an employee needed for data-scope decisions.</summary>
public sealed record EmployeeScopeInfo(int EmployeeId, int? DepartmentId, int? ManagerEmployeeId, bool IsActive);
