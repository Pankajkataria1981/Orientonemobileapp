using Dapper;

namespace Orient.Admin.Data;

/// <summary>A fuel-capture step catalog row (the system default for a step).</summary>
public sealed class FuelStepCatalogRow
{
    public int StepID { get; set; }
    public string StepCode { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool DefaultEnabled { get; set; }
    public bool DefaultRequired { get; set; }
    public int DefaultSortOrder { get; set; }
    public bool CanDisable { get; set; }
}

/// <summary>A raw scoped override for one step (NULL attribute = inherit).</summary>
public sealed class FuelStepOverride
{
    public int StepID { get; set; }
    public bool? Enabled { get; set; }
    public bool? Required { get; set; }
    public int? SortOrder { get; set; }
}

/// <summary>Reads the fuel-capture step catalog and the raw overrides for a given scope (Global/Role/User).</summary>
public sealed class FuelWorkflowRepository(Db db)
{
    public async Task<IReadOnlyList<FuelStepCatalogRow>> CatalogAsync(CancellationToken ct = default)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<FuelStepCatalogRow>(new CommandDefinition(
            "SELECT StepID, StepCode, DisplayName, DefaultEnabled, DefaultRequired, DefaultSortOrder, CanDisable FROM dbo.AppFuelCaptureStep ORDER BY DefaultSortOrder, StepID",
            cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<FuelStepOverride>> OverridesAsync(string scopeType, int? scopeId, CancellationToken ct = default)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<FuelStepOverride>(new CommandDefinition(
            @"SELECT StepID, Enabled, Required, SortOrder FROM dbo.AppFuelCaptureStepConfig
              WHERE ScopeType = @scopeType AND ((@scopeId IS NULL AND ScopeID IS NULL) OR ScopeID = @scopeId)",
            new { scopeType, scopeId }, cancellationToken: ct))).ToList();
    }
}
