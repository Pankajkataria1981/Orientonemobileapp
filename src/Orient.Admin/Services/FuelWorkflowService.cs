using Dapper;
using Orient.Admin.Data;
using Orient.Admin.Security;

namespace Orient.Admin.Services;

/// <summary>One submitted per-step override from the editor (null attribute = inherit / clear).</summary>
public readonly record struct FuelStepInput(int StepId, bool? Enabled, bool? Required, int? SortOrder);

/// <summary>
/// Writes fuel-capture workflow overrides for a scope (Global/Role/User), bumps the workflow version so phones
/// re-pull, and audits the change — all in one transaction. The resolver (FuelWorkflowProvider) does the Global→Role→User
/// merge at read time; this just persists the raw overrides for the chosen scope.
/// </summary>
public sealed class FuelWorkflowService(Db db, PortalAudit audit, ICurrentUser me)
{
    public async Task SaveAsync(string scopeType, int? scopeId, IReadOnlyList<FuelStepInput> steps, CancellationToken ct)
    {
        if (scopeType is not ("Global" or "Role" or "User")) throw new ReviewException("Invalid scope.");
        if (scopeType == "Global") scopeId = null;
        else if (scopeId is null) throw new ReviewException(scopeType == "Role" ? "Select a role." : "Select a user.");
        foreach (var s in steps)
            if (s.SortOrder is int so && (so < 1 || so > 99)) throw new ReviewException("Order must be between 1 and 99.");

        await db.InTransactionAsync(async (cn, tx) =>
        {
            var before = (await cn.QueryAsync<FuelStepOverride>(new CommandDefinition(
                @"SELECT StepID, Enabled, Required, SortOrder FROM dbo.AppFuelCaptureStepConfig
                  WHERE ScopeType = @scopeType AND ((@scopeId IS NULL AND ScopeID IS NULL) OR ScopeID = @scopeId)",
                new { scopeType, scopeId }, tx, cancellationToken: ct))).ToList();

            foreach (var s in steps)
            {
                await cn.ExecuteAsync(new CommandDefinition(
                    @"DELETE FROM dbo.AppFuelCaptureStepConfig
                      WHERE StepID = @StepId AND ScopeType = @scopeType AND ((@scopeId IS NULL AND ScopeID IS NULL) OR ScopeID = @scopeId)",
                    new { s.StepId, scopeType, scopeId }, tx, cancellationToken: ct));

                if (s.Enabled is not null || s.Required is not null || s.SortOrder is not null)
                    await cn.ExecuteAsync(new CommandDefinition(
                        @"INSERT dbo.AppFuelCaptureStepConfig (StepID, ScopeType, ScopeID, Enabled, Required, SortOrder, UpdatedByEmployeeID)
                          VALUES (@StepId, @scopeType, @scopeId, @Enabled, @Required, @SortOrder, @me)",
                        new { s.StepId, scopeType, scopeId, s.Enabled, s.Required, s.SortOrder, me = me.EmployeeId }, tx, cancellationToken: ct));
            }

            await cn.ExecuteAsync(new CommandDefinition(
                "UPDATE dbo.AppFuelCaptureWorkflowVersion SET Version = Version + 1, UpdatedUtc = SYSUTCDATETIME() WHERE WorkflowVersionID = 1",
                transaction: tx, cancellationToken: ct));

            await audit.WriteAsync(cn, tx, "FuelWorkflowChanged", "AppFuelCaptureStepConfig", $"{scopeType}:{scopeId?.ToString() ?? "all"}",
                new { scopeType, scopeId, steps = before }, new { scopeType, scopeId, steps }, ct);
        }, ct);
    }
}
