namespace Orient.Application.Fuel;

/// <summary>A fuel-capture step's system defaults (the catalog row).</summary>
public sealed record FuelStepCatalogEntry(string Code, bool DefaultEnabled, bool DefaultRequired, int DefaultSortOrder, bool CanDisable);

/// <summary>A scoped override. ScopeType is "Global" (ScopeId null), "Role" (ScopeId = RoleId) or "User" (ScopeId = EmployeeId).
/// A null attribute means "inherit from the next-broader scope".</summary>
public sealed record FuelStepScopedConfig(string Code, string ScopeType, int? ScopeId, bool? Enabled, bool? Required, int? SortOrder);

/// <summary>A resolved, enabled step in its final order with its effective mandatory flag.</summary>
public sealed record ResolvedFuelStep(string Code, bool Required, int Order);

/// <summary>
/// Pure resolution of the effective fuel-capture workflow for a caller. Precedence per step/attribute is
/// catalog default → Global → Role → User (later wins). The Role layer is "strictest wins" across the caller's roles:
/// enabled/required become true if ANY of their roles sets it true; SortOrder takes the smallest value any role sets.
/// A User-scope override is always the final say. Steps that resolve to disabled are dropped; the rest are returned
/// ordered by SortOrder (then Code). A step whose catalog CanDisable is false can never be turned off.
/// </summary>
public static class FuelWorkflowResolver
{
    public static IReadOnlyList<ResolvedFuelStep> Resolve(
        IReadOnlyList<FuelStepCatalogEntry> catalog, IReadOnlyList<FuelStepScopedConfig> config,
        IReadOnlyCollection<int> roleIds, int? employeeId)
    {
        var result = new List<ResolvedFuelStep>();
        foreach (var step in catalog)
        {
            var cfg = config.Where(c => c.Code == step.Code).ToList();
            var global = cfg.FirstOrDefault(c => c.ScopeType == "Global");
            var roles = cfg.Where(c => c.ScopeType == "Role" && c.ScopeId is int rid && roleIds.Contains(rid)).ToList();
            var user = employeeId is null ? null : cfg.FirstOrDefault(c => c.ScopeType == "User" && c.ScopeId == employeeId);

            // enabled: default -> Global -> Role (strictest: enabled if ANY role enables) -> User
            bool enabled = step.DefaultEnabled;
            if (global?.Enabled is bool ge) enabled = ge;
            if (roles.Any(r => r.Enabled is not null)) enabled = roles.Any(r => r.Enabled == true);
            if (user?.Enabled is bool ue) enabled = ue;
            if (!step.CanDisable) enabled = true;
            if (!enabled) continue;

            // required: same precedence, strictest across roles
            bool required = step.DefaultRequired;
            if (global?.Required is bool gr) required = gr;
            if (roles.Any(r => r.Required is not null)) required = roles.Any(r => r.Required == true);
            if (user?.Required is bool ur) required = ur;

            // order: default -> Global -> Role (smallest specified) -> User
            int order = step.DefaultSortOrder;
            if (global?.SortOrder is int go) order = go;
            var roleOrders = roles.Where(r => r.SortOrder is not null).Select(r => r.SortOrder!.Value).ToList();
            if (roleOrders.Count > 0) order = roleOrders.Min();
            if (user?.SortOrder is int uo) order = uo;

            result.Add(new ResolvedFuelStep(step.Code, required, order));
        }
        return result.OrderBy(s => s.Order).ThenBy(s => s.Code, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
