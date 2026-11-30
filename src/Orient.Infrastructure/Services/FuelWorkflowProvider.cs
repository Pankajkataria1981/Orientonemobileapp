using Dapper;
using Microsoft.Extensions.Caching.Memory;
using Orient.Application.Abstractions;
using Orient.Application.Fuel;

namespace Orient.Infrastructure.Services;

/// <summary>
/// Resolves the effective fuel-capture workflow for a caller from AppFuelCaptureStep (catalog) + AppFuelCaptureStepConfig
/// (scoped overrides). Precedence per step/attribute: catalog default → Global → Role → User (later wins). The Role
/// layer uses "strictest wins" across the caller's roles (enabled/required become true if ANY of their roles sets it
/// true); SortOrder takes the smallest value any role specifies. A User-scope override is always the final say.
/// The tables are tiny, so the whole set is cached 30s and invalidated when the workflow version changes.
/// </summary>
public sealed class FuelWorkflowProvider(IDbConnectionFactory factory, IMemoryCache cache) : IFuelWorkflowProvider
{
    private const string CacheKey = "orient:fuelworkflow:all";

    private sealed record StepRow(int StepID, string StepCode, string DisplayName, string? DisplayNameHindi,
        string EvidenceKind, bool DefaultEnabled, bool DefaultRequired, int DefaultSortOrder, bool CanDisable);
    private sealed record ConfigRow(int StepID, string ScopeType, int? ScopeID, bool? Enabled, bool? Required, int? SortOrder);
    private sealed record Snapshot(long Version, IReadOnlyList<StepRow> Steps, IReadOnlyList<ConfigRow> Config);

    public async Task<long> GetVersionAsync(CancellationToken ct = default) => (await LoadAsync(ct)).Version;

    public async Task<IReadOnlyList<EffectiveFuelStep>> GetEffectiveAsync(int? employeeId, CancellationToken ct = default)
    {
        var snap = await LoadAsync(ct);
        var roleIds = employeeId is null ? Array.Empty<int>() : await RolesForAsync(employeeId.Value, ct);

        var catalog = snap.Steps
            .Select(s => new FuelStepCatalogEntry(s.StepCode, s.DefaultEnabled, s.DefaultRequired, s.DefaultSortOrder, s.CanDisable)).ToList();
        var config = snap.Config.Join(snap.Steps, c => c.StepID, s => s.StepID,
            (c, s) => new FuelStepScopedConfig(s.StepCode, c.ScopeType, c.ScopeID, c.Enabled, c.Required, c.SortOrder)).ToList();

        var byCode = snap.Steps.ToDictionary(s => s.StepCode);
        return FuelWorkflowResolver.Resolve(catalog, config, roleIds, employeeId)
            .Select(r => new EffectiveFuelStep(r.Code, byCode[r.Code].DisplayName, byCode[r.Code].DisplayNameHindi, byCode[r.Code].EvidenceKind, r.Required, r.Order))
            .ToList();
    }

    public void Invalidate() => cache.Remove(CacheKey);

    private async Task<int[]> RolesForAsync(int employeeId, CancellationToken ct) =>
        (await cache.GetOrCreateAsync($"orient:emproles:{employeeId}", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            using var cn = await factory.OpenAsync(ct);
            var ids = await cn.QueryAsync<int>(new CommandDefinition(
                "SELECT RoleID FROM dbo.AppUserRole WHERE EmployeeID = @employeeId", new { employeeId }, cancellationToken: ct));
            return ids.ToArray();
        }))!;

    private async Task<Snapshot> LoadAsync(CancellationToken ct)
    {
        if (cache.TryGetValue(CacheKey, out Snapshot? snap) && snap is not null) return snap;
        using var cn = await factory.OpenAsync(ct);
        var version = await cn.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT ISNULL(MAX(Version),1) FROM dbo.AppFuelCaptureWorkflowVersion", cancellationToken: ct));
        var steps = (await cn.QueryAsync<StepRow>(new CommandDefinition(
            "SELECT StepID, StepCode, DisplayName, DisplayNameHindi, EvidenceKind, DefaultEnabled, DefaultRequired, DefaultSortOrder, CanDisable FROM dbo.AppFuelCaptureStep",
            cancellationToken: ct))).ToList();
        var config = (await cn.QueryAsync<ConfigRow>(new CommandDefinition(
            "SELECT StepID, ScopeType, ScopeID, Enabled, Required, SortOrder FROM dbo.AppFuelCaptureStepConfig", cancellationToken: ct))).ToList();
        snap = new Snapshot(version, steps, config);
        cache.Set(CacheKey, snap, TimeSpan.FromSeconds(30));
        return snap;
    }
}
