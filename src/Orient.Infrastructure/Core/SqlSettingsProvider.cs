using System.Globalization;
using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Orient.Application.Abstractions;

namespace Orient.Infrastructure.Core;

/// <summary>
/// Resolves effective settings: Global → Department → Employee. The whole AppSettings table is small, so it is
/// cached for 30 seconds and invalidated when AppSettingsVersion changes.
/// </summary>
public sealed class SqlSettingsProvider(IDbConnectionFactory factory, IMemoryCache cache) : ISettingsProvider
{
    private const string CacheKey = "orient:settings:all";
    private sealed record Row(string SettingKey, string ScopeType, int? ScopeID, string? SettingValue);
    private sealed record Snapshot(long Version, IReadOnlyList<Row> Rows);

    public async Task<long> GetVersionAsync(CancellationToken ct = default) => (await LoadAsync(ct)).Version;

    public async Task<IReadOnlyDictionary<string, string>> GetEffectiveAsync(int? employeeId, CancellationToken ct = default)
    {
        var snap = await LoadAsync(ct);
        int? departmentId = null;
        if (employeeId is not null)
        {
            departmentId = await cache.GetOrCreateAsync($"orient:empdept:{employeeId}", async e =>
            {
                e.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
                using var cn = await factory.OpenAsync(ct);
                return await cn.ExecuteScalarAsync<int?>(new CommandDefinition(
                    "SELECT DepartmentID FROM dbo.AppEmployee WHERE EmployeeID = @employeeId", new { employeeId }, cancellationToken: ct));
            });
        }

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in snap.Rows.Where(r => r.ScopeType == "Global")) result[r.SettingKey] = r.SettingValue ?? "";
        if (departmentId is not null)
            foreach (var r in snap.Rows.Where(r => r.ScopeType == "Department" && r.ScopeID == departmentId)) result[r.SettingKey] = r.SettingValue ?? "";
        if (employeeId is not null)
            foreach (var r in snap.Rows.Where(r => r.ScopeType == "Employee" && r.ScopeID == employeeId)) result[r.SettingKey] = r.SettingValue ?? "";
        return result;
    }

    public async Task<string?> GetAsync(string key, int? employeeId = null, CancellationToken ct = default)
    {
        var all = await GetEffectiveAsync(employeeId, ct);
        return all.TryGetValue(key, out var v) ? v : null;
    }

    public async Task<int> GetIntAsync(string key, int fallback, int? employeeId = null, CancellationToken ct = default) =>
        int.TryParse(await GetAsync(key, employeeId, ct), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    public async Task<decimal> GetDecimalAsync(string key, decimal fallback, int? employeeId = null, CancellationToken ct = default) =>
        decimal.TryParse(await GetAsync(key, employeeId, ct), NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    public async Task<bool> GetBoolAsync(string key, bool fallback, int? employeeId = null, CancellationToken ct = default)
    {
        var s = await GetAsync(key, employeeId, ct);
        if (s is null) return fallback;
        return s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1" || s.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    public void Invalidate() => cache.Remove(CacheKey);

    private async Task<Snapshot> LoadAsync(CancellationToken ct)
    {
        if (cache.TryGetValue(CacheKey, out Snapshot? snap) && snap is not null) return snap;
        using var cn = await factory.OpenAsync(ct);
        var version = await cn.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT ISNULL(MAX(Version),0) FROM dbo.AppSettingsVersion", cancellationToken: ct));
        var rows = (await cn.QueryAsync<Row>(new CommandDefinition(
            "SELECT SettingKey, ScopeType, ScopeID, SettingValue FROM dbo.AppSettings", cancellationToken: ct))).ToList();
        snap = new Snapshot(version, rows);
        cache.Set(CacheKey, snap, TimeSpan.FromSeconds(30));
        return snap;
    }
}
