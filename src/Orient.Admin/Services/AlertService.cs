using Dapper;
using Orient.Admin.Data;
using Orient.Admin.Security;
using Orient.Domain;

namespace Orient.Admin.Services;

/// <summary>Acknowledge / resolve / dismiss operational alerts (AppAlert) and fuel rule alerts (AppFuelFraudAlert). Audited.</summary>
public sealed class AlertService(Db db, PortalAudit audit, ICurrentUser me, IScopeResolver scopes)
{
    /// <summary>Security review M-04: no one may act on an alert about themselves, and only on alerts inside their data scope.</summary>
    private async Task EnsureMayActAsync(int? subjectEmployeeId, CancellationToken ct)
    {
        if (subjectEmployeeId is null) return;
        if (subjectEmployeeId == me.EmployeeId) throw new ReviewException("You cannot act on an alert raised about yourself.");
        if (!await scopes.CanAccessEmployeeAsync(subjectEmployeeId.Value, ct)) throw new ReviewException("This alert is outside your data scope.");
    }

    public async Task UpdateAlertAsync(long id, AlertStatus status, string? remarks, CancellationToken ct)
    {
        remarks = remarks?.Trim();
        if (status is AlertStatus.Resolved or AlertStatus.Dismissed && (remarks is null || remarks.Length < 3))
            throw new ReviewException("Remarks are required to resolve or dismiss an alert.");
        if (status == AlertStatus.Open) throw new ReviewException("Invalid status.");
        await db.InTransactionAsync(async (cn, tx) =>
        {
            var old = await cn.QuerySingleOrDefaultAsync<(byte Status, string? Remarks, int? EmployeeID)>(new CommandDefinition(
                "SELECT Status, ResolutionRemarks, EmployeeID FROM dbo.AppAlert WITH (UPDLOCK) WHERE AlertID = @id", new { id }, tx, cancellationToken: ct));
            if (old == default) throw new ReviewException("Alert not found.");
            await EnsureMayActAsync(old.EmployeeID, ct);
            if (old.Status is 3 or 4) throw new ReviewException("The alert is already closed.");
            await cn.ExecuteAsync(new CommandDefinition(status == AlertStatus.Acknowledged
                ? "UPDATE dbo.AppAlert SET Status = 2, AcknowledgedByEmployeeID = @me, AcknowledgedUtc = SYSUTCDATETIME(), ResolutionRemarks = ISNULL(@remarks, ResolutionRemarks) WHERE AlertID = @id"
                : "UPDATE dbo.AppAlert SET Status = @status, ResolvedByEmployeeID = @me, ResolvedUtc = SYSUTCDATETIME(), ResolutionRemarks = @remarks, AcknowledgedByEmployeeID = ISNULL(AcknowledgedByEmployeeID, @me), AcknowledgedUtc = ISNULL(AcknowledgedUtc, SYSUTCDATETIME()) WHERE AlertID = @id",
                new { id, me = me.EmployeeId, remarks, status = (byte)status }, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "Alert." + status, "AppAlert", id, new { Status = ((AlertStatus)old.Status).ToString(), old.Remarks },
                new { Status = status.ToString(), Remarks = remarks }, ct);
        }, ct);
    }

    public async Task UpdateFuelAlertAsync(long id, AlertStatus status, string? remarks, CancellationToken ct)
    {
        remarks = remarks?.Trim();
        if (status is AlertStatus.Resolved or AlertStatus.Dismissed && (remarks is null || remarks.Length < 3))
            throw new ReviewException("Remarks are required to resolve or dismiss an alert.");
        if (status == AlertStatus.Open) throw new ReviewException("Invalid status.");
        await db.InTransactionAsync(async (cn, tx) =>
        {
            var old = await cn.QuerySingleOrDefaultAsync<(byte Status, string? Remarks, int? EmployeeID)>(new CommandDefinition(
                "SELECT a.Status, a.ResolutionRemarks, t.EmployeeID FROM dbo.AppFuelFraudAlert AS a WITH (UPDLOCK) JOIN dbo.AppFuelTransaction AS t ON t.FuelTransactionID = a.FuelTransactionID WHERE a.FuelFraudAlertID = @id",
                new { id }, tx, cancellationToken: ct));
            if (old == default) throw new ReviewException("Alert not found.");
            await EnsureMayActAsync(old.EmployeeID, ct);
            if (old.Status is 3 or 4) throw new ReviewException("The alert is already closed.");
            await cn.ExecuteAsync(new CommandDefinition(status == AlertStatus.Acknowledged
                ? "UPDATE dbo.AppFuelFraudAlert SET Status = 2, ResolutionRemarks = ISNULL(@remarks, ResolutionRemarks) WHERE FuelFraudAlertID = @id"
                : "UPDATE dbo.AppFuelFraudAlert SET Status = @status, ResolvedByEmployeeID = @me, ResolvedUtc = SYSUTCDATETIME(), ResolutionRemarks = @remarks WHERE FuelFraudAlertID = @id",
                new { id, me = me.EmployeeId, remarks, status = (byte)status }, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "FuelAlert." + status, "AppFuelFraudAlert", id, new { Status = ((AlertStatus)old.Status).ToString(), old.Remarks },
                new { Status = status.ToString(), Remarks = remarks }, ct);
        }, ct);
    }
}
