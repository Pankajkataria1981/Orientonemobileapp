using Orient.Application.Fuel;
using Xunit;

namespace Orient.Tests.Unit;

public sealed class FuelWorkflowResolverTests
{
    // Catalog mirrors migration 0032: PumpBefore optional, plate non-disableable, Selfie required.
    private static List<FuelStepCatalogEntry> Catalog() => new()
    {
        new("Plate", true, true, 1, CanDisable: false),
        new("PumpBefore", true, false, 2, true),
        new("PumpAfter", true, true, 3, true),
        new("Odometer", true, true, 4, true),
        new("Receipt", true, true, 5, true),
        new("Selfie", true, true, 6, true),
    };

    private static IReadOnlyList<ResolvedFuelStep> Resolve(IEnumerable<FuelStepScopedConfig> cfg, int[]? roles = null, int? emp = null) =>
        FuelWorkflowResolver.Resolve(Catalog(), cfg.ToList(), roles ?? Array.Empty<int>(), emp);

    [Fact]
    public void Defaults_give_all_six_steps_in_catalog_order()
    {
        var steps = Resolve(Array.Empty<FuelStepScopedConfig>());
        Assert.Equal(new[] { "Plate", "PumpBefore", "PumpAfter", "Odometer", "Receipt", "Selfie" }, steps.Select(s => s.Code));
        Assert.False(steps.Single(s => s.Code == "PumpBefore").Required);
        Assert.True(steps.Single(s => s.Code == "Plate").Required);
    }

    [Fact]
    public void Global_disable_drops_the_step()
    {
        var steps = Resolve(new[] { new FuelStepScopedConfig("PumpBefore", "Global", null, Enabled: false, null, null) });
        Assert.DoesNotContain(steps, s => s.Code == "PumpBefore");
        Assert.Equal(5, steps.Count);
    }

    [Fact]
    public void NonDisableable_step_stays_even_when_config_disables_it()
    {
        var steps = Resolve(new[] { new FuelStepScopedConfig("Plate", "Global", null, Enabled: false, null, null) });
        Assert.Contains(steps, s => s.Code == "Plate");
    }

    [Fact]
    public void User_overrides_Role_overrides_Global_for_required()
    {
        // Receipt: Global optional, Role mandatory, User optional -> User wins (optional).
        var cfg = new[]
        {
            new FuelStepScopedConfig("Receipt", "Global", null, null, Required: false, null),
            new FuelStepScopedConfig("Receipt", "Role", 7, null, Required: true, null),
            new FuelStepScopedConfig("Receipt", "User", 42, null, Required: false, null),
        };
        var steps = Resolve(cfg, roles: new[] { 7 }, emp: 42);
        Assert.False(steps.Single(s => s.Code == "Receipt").Required);
    }

    [Fact]
    public void Role_overrides_Global_when_no_user_override()
    {
        var cfg = new[]
        {
            new FuelStepScopedConfig("Receipt", "Global", null, null, Required: false, null),
            new FuelStepScopedConfig("Receipt", "Role", 7, null, Required: true, null),
        };
        Assert.True(Resolve(cfg, roles: new[] { 7 }, emp: 42).Single(s => s.Code == "Receipt").Required);
    }

    [Fact]
    public void Strictest_wins_across_roles_for_required()
    {
        // Two roles: one marks optional, the other mandatory -> mandatory (strictest) wins.
        var cfg = new[]
        {
            new FuelStepScopedConfig("Selfie", "Role", 1, null, Required: false, null),
            new FuelStepScopedConfig("Selfie", "Role", 2, null, Required: true, null),
        };
        Assert.True(Resolve(cfg, roles: new[] { 1, 2 }, emp: 9).Single(s => s.Code == "Selfie").Required);
    }

    [Fact]
    public void Strictest_wins_across_roles_for_enabled()
    {
        // PumpBefore: one role disables, another enables -> enabled (strictest = capture it).
        var cfg = new[]
        {
            new FuelStepScopedConfig("PumpBefore", "Role", 1, Enabled: false, null, null),
            new FuelStepScopedConfig("PumpBefore", "Role", 2, Enabled: true, null, null),
        };
        Assert.Contains(Resolve(cfg, roles: new[] { 1, 2 }, emp: 9), s => s.Code == "PumpBefore");
    }

    [Fact]
    public void User_can_disable_what_a_role_enables()
    {
        var cfg = new[]
        {
            new FuelStepScopedConfig("PumpBefore", "Role", 1, Enabled: true, null, null),
            new FuelStepScopedConfig("PumpBefore", "User", 9, Enabled: false, null, null),
        };
        Assert.DoesNotContain(Resolve(cfg, roles: new[] { 1 }, emp: 9), s => s.Code == "PumpBefore");
    }

    [Fact]
    public void A_role_the_caller_lacks_is_ignored()
    {
        var cfg = new[] { new FuelStepScopedConfig("Receipt", "Role", 99, Enabled: false, null, null) };
        Assert.Contains(Resolve(cfg, roles: new[] { 1 }, emp: 9), s => s.Code == "Receipt"); // role 99 not held -> no effect
    }

    [Fact]
    public void Order_global_reorders_then_user_wins_then_role_is_smallest()
    {
        // Put Selfie first via Global order 0; Role sets 2 and 5 -> smallest (2); User sets 1 -> User wins (1).
        var cfg = new[]
        {
            new FuelStepScopedConfig("Selfie", "Global", null, null, null, SortOrder: 0),
            new FuelStepScopedConfig("Odometer", "Role", 1, null, null, SortOrder: 5),
            new FuelStepScopedConfig("Odometer", "Role", 2, null, null, SortOrder: 2),
            new FuelStepScopedConfig("Odometer", "User", 9, null, null, SortOrder: 1),
        };
        var steps = Resolve(cfg, roles: new[] { 1, 2 }, emp: 9);
        Assert.Equal("Selfie", steps[0].Code);            // global order 0 floats it to the top
        Assert.Equal(1, steps.Single(s => s.Code == "Odometer").Order); // user order 1 wins over role-min 2
    }
}
