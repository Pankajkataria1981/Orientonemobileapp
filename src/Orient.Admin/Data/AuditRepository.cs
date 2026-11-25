using System.Data;
using Dapper;
using Orient.Admin.Infrastructure;

namespace Orient.Admin.Data;

public sealed class AuditFilter : ListQuery
{
    public string Tab { get; set; } = "audit";   // audit | logins | security | access
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public string? Actor { get; set; }
    public string? EntityType { get; set; }
    public string? Action { get; set; }
    public string? EntityId { get; set; }
    public byte? Result { get; set; }
}

public sealed class AuditRow
{
    public long AuditID { get; set; }
    public DateTime OccurredUtc { get; set; }
    public int? ActorEmployeeID { get; set; }
    public string? ActorName { get; set; }
    public string ActorType { get; set; } = "";
    public string Action { get; set; } = "";
    public string EntityType { get; set; } = "";
    public string? EntityID { get; set; }
    public string? OldValues { get; set; }
    public string? NewValues { get; set; }
    public string? IpAddress { get; set; }
    public string? CorrelationId { get; set; }
    public string? RowHashHex { get; set; }
    public int Total { get; set; }
}

public sealed class ChainResult
{
    public bool IsValid { get; set; }
    public long RowsChecked { get; set; }
    public long? FirstBrokenAuditID { get; set; }
    public string? Problem { get; set; }
    public long? FromAuditID { get; set; }
    public long? ToAuditID { get; set; }
    public byte[]? HeadRowHash { get; set; }
    public string HeadHex => HeadRowHash is null ? "" : Convert.ToHexString(HeadRowHash).ToLowerInvariant();
    public DateTime VerifiedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class LoginAuditRow
{
    public long LoginAuditID { get; set; }
    public DateTime AttemptUtc { get; set; }
    public string EmployeeCodeEntered { get; set; } = "";
    public string? FullName { get; set; }
    public string Channel { get; set; } = "";
    public byte Result { get; set; }
    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }
    public string? AppVersion { get; set; }
    public Guid? DeviceID { get; set; }
    public string? Details { get; set; }
    public int Total { get; set; }
}

public sealed class SecurityEventRow
{
    public long SecurityEventID { get; set; }
    public DateTime OccurredUtc { get; set; }
    public string EventType { get; set; } = "";
    public byte Severity { get; set; }
    public string? FullName { get; set; }
    public Guid? DeviceID { get; set; }
    public string? IpAddress { get; set; }
    public string? Details { get; set; }
    public int Total { get; set; }
}

public sealed class AccessLogRow
{
    public long DataAccessLogID { get; set; }
    public DateTime AccessedUtc { get; set; }
    public string? Viewer { get; set; }
    public string? Subject { get; set; }
    public string AccessType { get; set; } = "";
    public string? EntityType { get; set; }
    public string? EntityID { get; set; }
    public string? IpAddress { get; set; }
    public string? Details { get; set; }
    public int Total { get; set; }
}

/// <summary>Audit / security read models. The audit log is read-only (append-only table protected by trigger + DENY).</summary>
public sealed class AuditRepository(Db db)
{
    private static object P(AuditFilter f) => new
    {
        From = f.From?.Date, To = f.To?.Date.AddDays(1), Actor = Like(f.Actor), EntityType = Blank(f.EntityType), Action = Like(f.Action),
        EntityId = Blank(f.EntityId), f.Result, f.Offset, f.PageSize
    };
    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    private static string? Like(string? s) => string.IsNullOrWhiteSpace(s) ? null : "%" + s.Trim() + "%";

    public async Task<PagedList<AuditRow>> AuditAsync(AuditFilter f, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<AuditRow>(new CommandDefinition(@"
SELECT a.AuditID, a.OccurredUtc, a.ActorEmployeeID, e.FullName + N' (' + e.EmployeeCode + N')' AS ActorName, a.ActorType, a.Action, a.EntityType, a.EntityID,
       a.OldValues, a.NewValues, a.IpAddress, a.CorrelationId, LOWER(CONVERT(VARCHAR(64), a.RowHash, 2)) AS RowHashHex, COUNT(*) OVER () AS Total
FROM dbo.AppAuditLog AS a LEFT JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.ActorEmployeeID
WHERE (@From IS NULL OR a.OccurredUtc >= @From) AND (@To IS NULL OR a.OccurredUtc < @To)
  AND (@Actor IS NULL OR e.FullName LIKE @Actor OR e.EmployeeCode LIKE @Actor)
  AND (@EntityType IS NULL OR a.EntityType = @EntityType) AND (@Action IS NULL OR a.Action LIKE @Action)
  AND (@EntityId IS NULL OR a.EntityID = @EntityId)
ORDER BY a.AuditID DESC OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", P(f), cancellationToken: ct, commandTimeout: 120));
        return PagedList<AuditRow>.From(rows, f, r => r.Total);
    }

    public async Task<IReadOnlyList<string>> EntityTypesAsync(CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<string>(new CommandDefinition("SELECT DISTINCT EntityType FROM dbo.AppAuditLog ORDER BY EntityType", cancellationToken: ct))).ToList();
    }

    public async Task<ChainResult> VerifyChainAsync(long? fromId, long? toId, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return await cn.QuerySingleAsync<ChainResult>(new CommandDefinition("dbo.usp_AppAuditLog_VerifyChain",
            new { FromAuditID = fromId, ToAuditID = toId }, commandType: CommandType.StoredProcedure, cancellationToken: ct, commandTimeout: 600));
    }

    public async Task<PagedList<LoginAuditRow>> LoginsAsync(AuditFilter f, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<LoginAuditRow>(new CommandDefinition(@"
SELECT l.LoginAuditID, l.AttemptUtc, l.EmployeeCodeEntered, e.FullName, l.Channel, l.Result, l.IpAddress, l.UserAgent, l.AppVersion, l.DeviceID, l.Details,
       COUNT(*) OVER () AS Total
FROM dbo.AppLoginAudit AS l LEFT JOIN dbo.AppEmployee AS e ON e.EmployeeID = l.EmployeeID
WHERE (@From IS NULL OR l.AttemptUtc >= @From) AND (@To IS NULL OR l.AttemptUtc < @To)
  AND (@Actor IS NULL OR l.EmployeeCodeEntered LIKE @Actor OR e.FullName LIKE @Actor) AND (@Result IS NULL OR l.Result = @Result)
ORDER BY l.LoginAuditID DESC OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", P(f), cancellationToken: ct));
        return PagedList<LoginAuditRow>.From(rows, f, r => r.Total);
    }

    public async Task<PagedList<SecurityEventRow>> SecurityEventsAsync(AuditFilter f, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<SecurityEventRow>(new CommandDefinition(@"
SELECT s.SecurityEventID, s.OccurredUtc, s.EventType, s.Severity, e.FullName + N' (' + e.EmployeeCode + N')' AS FullName, s.DeviceID, s.IpAddress, s.Details,
       COUNT(*) OVER () AS Total
FROM dbo.AppSecurityEvent AS s LEFT JOIN dbo.AppEmployee AS e ON e.EmployeeID = s.EmployeeID
WHERE (@From IS NULL OR s.OccurredUtc >= @From) AND (@To IS NULL OR s.OccurredUtc < @To)
  AND (@Actor IS NULL OR e.FullName LIKE @Actor OR e.EmployeeCode LIKE @Actor) AND (@Action IS NULL OR s.EventType LIKE @Action)
ORDER BY s.SecurityEventID DESC OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", P(f), cancellationToken: ct));
        return PagedList<SecurityEventRow>.From(rows, f, r => r.Total);
    }

    public async Task<PagedList<AccessLogRow>> AccessAsync(AuditFilter f, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<AccessLogRow>(new CommandDefinition(@"
SELECT d.DataAccessLogID, d.AccessedUtc, v.FullName + N' (' + v.EmployeeCode + N')' AS Viewer, s.FullName + N' (' + s.EmployeeCode + N')' AS Subject,
       d.AccessType, d.EntityType, d.EntityID, d.IpAddress, d.Details, COUNT(*) OVER () AS Total
FROM dbo.AppDataAccessLog AS d LEFT JOIN dbo.AppEmployee AS v ON v.EmployeeID = d.ViewerEmployeeID LEFT JOIN dbo.AppEmployee AS s ON s.EmployeeID = d.SubjectEmployeeID
WHERE (@From IS NULL OR d.AccessedUtc >= @From) AND (@To IS NULL OR d.AccessedUtc < @To)
  AND (@Actor IS NULL OR v.FullName LIKE @Actor OR v.EmployeeCode LIKE @Actor OR s.FullName LIKE @Actor OR s.EmployeeCode LIKE @Actor)
  AND (@Action IS NULL OR d.AccessType LIKE @Action)
ORDER BY d.DataAccessLogID DESC OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", P(f), cancellationToken: ct));
        return PagedList<AccessLogRow>.From(rows, f, r => r.Total);
    }
}
