using Dapper;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;

namespace Orient.Admin.Data;

public sealed class AlertFilter : ListQuery
{
    public string Tab { get; set; } = "alerts";   // alerts | fuel
    public byte? Status { get; set; }
    public bool OpenOnly { get; set; } = true;
    public byte? Severity { get; set; }
    public short? Type { get; set; }
    public int? DepartmentId { get; set; }
    public int? EmployeeId { get; set; }
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public string? Rule { get; set; }
}

public sealed class AlertRow
{
    public long AlertID { get; set; }
    public short AlertType { get; set; }
    public byte Severity { get; set; }
    public byte Status { get; set; }
    public string DedupKey { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Message { get; set; }
    public string? Details { get; set; }
    public int? EmployeeID { get; set; }
    public string? EmployeeName { get; set; }
    public string? EmployeeCode { get; set; }
    public Guid? DeviceID { get; set; }
    public byte? ReferenceType { get; set; }
    public Guid? ReferenceID { get; set; }
    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public int OccurrenceCount { get; set; }
    public string? AcknowledgedBy { get; set; }
    public DateTime? AcknowledgedUtc { get; set; }
    public string? ResolvedBy { get; set; }
    public DateTime? ResolvedUtc { get; set; }
    public string? ResolutionRemarks { get; set; }
    public int Total { get; set; }
}

public sealed class AlertRepository(Db db)
{
    private const string Select = @"
SELECT a.AlertID, a.AlertType, a.Severity, a.Status, a.DedupKey, a.Title, a.Message, a.Details, a.EmployeeID, e.FullName AS EmployeeName, e.EmployeeCode,
       a.DeviceID, a.ReferenceType, a.ReferenceID, a.Latitude, a.Longitude, a.FirstSeenUtc, a.LastSeenUtc, a.OccurrenceCount,
       ak.FullName AS AcknowledgedBy, a.AcknowledgedUtc, rs.FullName AS ResolvedBy, a.ResolvedUtc, a.ResolutionRemarks";

    private static string ScopeSql(DataScope scope, string col) => scope.IsAll ? "1 = 1" : $"({col} IS NOT NULL AND {scope.Sql(col)})";

    public async Task<PagedList<AlertRow>> AlertsAsync(AlertFilter f, DataScope scope, CancellationToken ct)
    {
        var p = scope.AddTo(new DynamicParameters(f));
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<AlertRow>(new CommandDefinition(Select + $@", COUNT(*) OVER () AS Total
FROM dbo.AppAlert AS a
LEFT JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.EmployeeID
LEFT JOIN dbo.AppEmployee AS ak ON ak.EmployeeID = a.AcknowledgedByEmployeeID
LEFT JOIN dbo.AppEmployee AS rs ON rs.EmployeeID = a.ResolvedByEmployeeID
WHERE {ScopeSql(scope, "a.EmployeeID")}
  AND (@Status IS NULL OR a.Status = @Status) AND (@OpenOnly = 0 OR a.Status IN (1, 2))
  AND (@Severity IS NULL OR a.Severity >= @Severity) AND (@Type IS NULL OR a.AlertType = @Type)
  AND (@DepartmentId IS NULL OR a.DepartmentID = @DepartmentId OR e.DepartmentID = @DepartmentId)
  AND (@EmployeeId IS NULL OR a.EmployeeID = @EmployeeId)
  AND (@From IS NULL OR a.LastSeenUtc >= @From) AND (@To IS NULL OR a.FirstSeenUtc < DATEADD(DAY, 1, @To))
ORDER BY CASE WHEN a.Status IN (1, 2) THEN 0 ELSE 1 END, a.Severity DESC, a.LastSeenUtc DESC
OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", p, cancellationToken: ct));
        return PagedList<AlertRow>.From(rows, f, r => r.Total);
    }

    public async Task<AlertRow?> AlertAsync(long id, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return await cn.QuerySingleOrDefaultAsync<AlertRow>(new CommandDefinition(Select + @"
FROM dbo.AppAlert AS a
LEFT JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.EmployeeID
LEFT JOIN dbo.AppEmployee AS ak ON ak.EmployeeID = a.AcknowledgedByEmployeeID
LEFT JOIN dbo.AppEmployee AS rs ON rs.EmployeeID = a.ResolvedByEmployeeID
WHERE a.AlertID = @id", new { id }, cancellationToken: ct));
    }

    public async Task<PagedList<FuelAlertRow>> FuelAlertsAsync(AlertFilter f, DataScope scope, CancellationToken ct)
    {
        var p = scope.AddTo(new DynamicParameters(f));
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<FuelAlertRow>(new CommandDefinition($@"
SELECT a.FuelFraudAlertID, a.FuelTransactionID, a.RuleCode, a.Explanation, a.ScoreContribution, a.RiskLevel, a.Status, a.RelatedFuelTransactionID,
       a.CreatedUtc, r.FullName AS ResolvedBy, a.ResolvedUtc, a.ResolutionRemarks, e.FullName + N' (' + e.EmployeeCode + N')' AS EmployeeName,
       t.VehicleNumber, t.EmployeeID, COUNT(*) OVER () AS Total
FROM dbo.AppFuelFraudAlert AS a
JOIN dbo.AppFuelTransaction AS t ON t.FuelTransactionID = a.FuelTransactionID
JOIN dbo.AppEmployee AS e ON e.EmployeeID = t.EmployeeID
LEFT JOIN dbo.AppEmployee AS r ON r.EmployeeID = a.ResolvedByEmployeeID
WHERE {scope.Sql("t.EmployeeID")}
  AND (@Status IS NULL OR a.Status = @Status) AND (@OpenOnly = 0 OR a.Status IN (1, 2))
  AND (@Rule IS NULL OR a.RuleCode = @Rule) AND (@DepartmentId IS NULL OR e.DepartmentID = @DepartmentId)
  AND (@EmployeeId IS NULL OR t.EmployeeID = @EmployeeId)
  AND (@From IS NULL OR a.CreatedUtc >= @From) AND (@To IS NULL OR a.CreatedUtc < DATEADD(DAY, 1, @To))
ORDER BY CASE WHEN a.Status IN (1, 2) THEN 0 ELSE 1 END, a.RiskLevel DESC, a.CreatedUtc DESC
OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", p, cancellationToken: ct));
        return PagedList<FuelAlertRow>.From(rows, f, r => r.Total);
    }

    public async Task<IReadOnlyList<string>> FuelRuleCodesAsync(CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<string>(new CommandDefinition("SELECT DISTINCT RuleCode FROM dbo.AppFuelFraudAlert ORDER BY RuleCode", cancellationToken: ct))).ToList();
    }

    public async Task<int?> FuelAlertEmployeeAsync(long id, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return await cn.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT t.EmployeeID FROM dbo.AppFuelFraudAlert AS a JOIN dbo.AppFuelTransaction AS t ON t.FuelTransactionID = a.FuelTransactionID WHERE a.FuelFraudAlertID = @id",
            new { id }, cancellationToken: ct));
    }
}
