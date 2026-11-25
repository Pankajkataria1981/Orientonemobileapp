using Dapper;
using Orient.Admin.Infrastructure;

namespace Orient.Admin.Data;

public sealed class SettingRow
{
    public string SettingKey { get; set; } = "";
    public string ScopeType { get; set; } = "Global";
    public int? ScopeID { get; set; }
    public string? ScopeName { get; set; }
    public string? SettingValue { get; set; }
    public string DataType { get; set; } = "string";
    public string Category { get; set; } = "";
    public string? Description { get; set; }
    public string? DefaultValue { get; set; }
    public decimal? MinValue { get; set; }
    public decimal? MaxValue { get; set; }
    public bool IsEmployeeVisible { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public string? UpdatedBy { get; set; }
    public int Overrides { get; set; }
}

public sealed class SettingHistoryRow
{
    public long SettingsHistoryID { get; set; }
    public string SettingKey { get; set; } = "";
    public string ScopeType { get; set; } = "";
    public int? ScopeID { get; set; }
    public string? ScopeName { get; set; }
    public string? OldValue { get; set; }
    public string? NewValue { get; set; }
    public long SettingsVersion { get; set; }
    public string? ChangedBy { get; set; }
    public DateTime ChangedUtc { get; set; }
    public string? Reason { get; set; }
    public int Total { get; set; }
}

public sealed class SettingsRepository(Db db)
{
    private const string ScopeName = @"CASE s.ScopeType WHEN 'Department' THEN (SELECT d.DepartmentName + N' (' + d.DepartmentCode + N')' FROM dbo.AppDepartment AS d WHERE d.DepartmentID = s.ScopeID)
                                     WHEN 'Employee' THEN (SELECT e.FullName + N' (' + e.EmployeeCode + N')' FROM dbo.AppEmployee AS e WHERE e.EmployeeID = s.ScopeID) END";

    public async Task<(long Version, IReadOnlyList<SettingRow> Global, IReadOnlyList<SettingRow> Overrides)> AllAsync(CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        using var m = await cn.QueryMultipleAsync(new CommandDefinition($@"
SELECT ISNULL(MAX(Version), 0) FROM dbo.AppSettingsVersion;
SELECT s.SettingKey, s.ScopeType, s.ScopeID, s.SettingValue, s.DataType, s.Category, s.Description, s.DefaultValue, s.MinValue, s.MaxValue,
       s.IsEmployeeVisible, s.UpdatedUtc, u.FullName AS UpdatedBy,
       (SELECT COUNT(*) FROM dbo.AppSettings AS o WHERE o.SettingKey = s.SettingKey AND o.ScopeType <> 'Global') AS Overrides
FROM dbo.AppSettings AS s LEFT JOIN dbo.AppEmployee AS u ON u.EmployeeID = s.UpdatedByEmployeeID
WHERE s.ScopeType = 'Global' ORDER BY s.Category, s.SettingKey;
SELECT s.SettingKey, s.ScopeType, s.ScopeID, {ScopeName} AS ScopeName, s.SettingValue, g.DataType, g.Category, s.UpdatedUtc, u.FullName AS UpdatedBy
FROM dbo.AppSettings AS s JOIN dbo.AppSettings AS g ON g.SettingKey = s.SettingKey AND g.ScopeType = 'Global'
LEFT JOIN dbo.AppEmployee AS u ON u.EmployeeID = s.UpdatedByEmployeeID
WHERE s.ScopeType <> 'Global' ORDER BY s.SettingKey, s.ScopeType, s.ScopeID;", cancellationToken: ct));
        var version = await m.ReadSingleAsync<long>();
        return (version, (await m.ReadAsync<SettingRow>()).ToList(), (await m.ReadAsync<SettingRow>()).ToList());
    }

    public async Task<SettingRow?> GlobalAsync(string key, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return await cn.QuerySingleOrDefaultAsync<SettingRow>(new CommandDefinition(@"
SELECT SettingKey, ScopeType, ScopeID, SettingValue, DataType, Category, Description, DefaultValue, MinValue, MaxValue, IsEmployeeVisible, UpdatedUtc
FROM dbo.AppSettings WHERE SettingKey = @key AND ScopeType = 'Global'", new { key }, cancellationToken: ct));
    }

    public async Task<PagedList<SettingHistoryRow>> HistoryAsync(string? key, ListQuery q, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<SettingHistoryRow>(new CommandDefinition($@"
SELECT s.SettingsHistoryID, s.SettingKey, s.ScopeType, s.ScopeID, {ScopeName} AS ScopeName, s.OldValue, s.NewValue, s.SettingsVersion,
       u.FullName AS ChangedBy, s.ChangedUtc, s.Reason, COUNT(*) OVER () AS Total
FROM dbo.AppSettingsHistory AS s LEFT JOIN dbo.AppEmployee AS u ON u.EmployeeID = s.ChangedByEmployeeID
WHERE (@key IS NULL OR s.SettingKey = @key)
ORDER BY s.SettingsHistoryID DESC OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", new { key, q.Offset, q.PageSize }, cancellationToken: ct));
        return PagedList<SettingHistoryRow>.From(rows, q, r => r.Total);
    }
}
