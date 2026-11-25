using Dapper;
using Orient.Application.Abstractions;
using Orient.Application.Common;
using Orient.Application.Rules;
using Orient.Application.Validation;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Core;
using Orient.Infrastructure.Data;
using Orient.Infrastructure.Verification;

namespace Orient.Infrastructure.Services;

/// <summary>Reviewer decisions (attendance/fuel verify, visit approve): AppApprovalHistory + audit + notification. Flags are never "fraud" verdicts.</summary>
public static class ReviewService
{
    public static async Task<SubmitResult> DecideAsync(IngestionSupport s, EmployeeDirectory directory, CallerContext caller, OwnerType ownerType, Guid id,
        ReviewDecisionRequest req, string permission, CancellationToken ct)
    {
        RequestValidators.Validate(req);
        if (!caller.Has(permission)) throw OrientApiException.Forbidden("You do not have permission to review this record.");
        var now = s.Clock.UtcNow;
        OwnerInfo? owner;
        using (var cn0 = await s.Factory.OpenAsync(ct))
            owner = await OwnerTables.GetAsync(cn0, null, ownerType, id, ct);
        if (owner is null) throw OrientApiException.NotFound();
        if (owner.EmployeeId == caller.EmployeeId) throw OrientApiException.Forbidden("You cannot review your own record.");
        await directory.EnsureCanAccessAsync(caller, owner.EmployeeId, permission, ct);

        return await Db.InTransactionAsync(s.Factory, async (cn, tx) =>
        {
            var current = await OwnerTables.GetAsync(cn, tx, ownerType, id, ct, lockRow: true) ?? throw OrientApiException.NotFound();
            var (table, idCol, _, _) = OwnerTables.For(ownerType);
            var remarks = req.Remarks.Trim();
            await cn.ExecuteAsync(new CommandDefinition($"""
                UPDATE {table} SET VerificationStatus = @status, ReviewedByEmployeeID = @me, ReviewedUtc = @now, ReviewerRemarks = @remarks, UpdatedUtc = @now
                WHERE {idCol} = @id;
                INSERT dbo.AppApprovalHistory (OwnerType, OwnerID, FromStatus, ToStatus, Remarks, DecidedByEmployeeID, DecidedUtc)
                VALUES (@ot, @id, @from, @status, @remarks, @me, @now);
                """, new { status = (byte)req.Decision, me = caller.EmployeeId, now, remarks, id, ot = (byte)ownerType, from = (byte)current.Status }, tx, cancellationToken: ct));
            if (ownerType == OwnerType.Visit)
                await cn.ExecuteAsync(new CommandDefinition(
                    "INSERT dbo.AppVisitApproval (VisitID, Decision, Remarks, DecidedByEmployeeID, DecidedUtc) VALUES (@id, @status, @remarks, @me, @now)",
                    new { id, status = (byte)req.Decision, remarks, me = caller.EmployeeId, now }, tx, cancellationToken: ct));
            if (ownerType == OwnerType.Fuel && req.Decision != VerificationStatus.Flagged)
            {
                await cn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.AppFuelFraudAlert SET Status = 3, ResolvedByEmployeeID = @me, ResolvedUtc = @now, ResolutionRemarks = @remarks
                    WHERE FuelTransactionID = @id AND Status IN (1, 2)
                    """, new { id, me = caller.EmployeeId, now, remarks }, tx, cancellationToken: ct));
                if (req.Decision == VerificationStatus.Verified)
                    await FuelVehicleOdometer.AcceptAsync(cn, tx, id, ct);
            }
            await VerificationWriter.InsertAsync(cn, tx, ownerType, id,
                new[] { new RuleResult("REVIEW_DECISION", req.Decision != VerificationStatus.Rejected, 0, $"{req.Decision} by reviewer: {remarks}") }, now, ct,
                new HashSet<string>());
            await cn.ExecuteAsync(new CommandDefinition(
                "UPDATE dbo.AppVerificationResult SET Source = 'Reviewer', EvaluatedByEmployeeID = @me WHERE OwnerType = @ot AND OwnerID = @id AND RuleCode = 'REVIEW_DECISION' AND EvaluatedUtc = @now",
                new { me = caller.EmployeeId, ot = (byte)ownerType, id, now }, tx, cancellationToken: ct));
            await SqlAuditWriter.WriteAsync(new AuditEntry($"{ownerType}Review", table.Replace("dbo.", ""), id.ToString(), caller.EmployeeId,
                OldValues: $"{{\"Status\":\"{current.Status}\"}}", NewValues: $"{{\"Status\":\"{req.Decision}\"}}", IpAddress: caller.IpAddress, CorrelationId: caller.CorrelationId), cn, tx, ct);
            await OpsWriter.NotifyAsync(cn, tx, current.EmployeeId, $"{ownerType} {req.Decision.ToString().ToLowerInvariant()}", remarks, "Review", ownerType, id, ct);
            return new SubmitResult { Id = id, Status = req.Decision, ServerReceivedUtc = current.ServerReceivedUtc };
        }, ct);
    }
}

/// <summary>Maintains AppVehicleMaster.LastAcceptedOdometerKm when a fuel transaction is accepted (never moves backwards).</summary>
public static class FuelVehicleOdometer
{
    public static Task AcceptAsync(System.Data.IDbConnection cn, System.Data.IDbTransaction? tx, Guid fuelTransactionId, CancellationToken ct) =>
        cn.ExecuteAsync(new CommandDefinition("""
            UPDATE v SET LastAcceptedOdometerKm = f.OdometerKm, LastAcceptedOdometerUtc = f.DeviceCaptureTimeUtc, LastFuelTransactionID = f.FuelTransactionID,
                         UpdatedUtc = SYSUTCDATETIME()
            FROM dbo.AppVehicleMaster AS v JOIN dbo.AppFuelTransaction AS f ON f.VehicleID = v.VehicleID
            WHERE f.FuelTransactionID = @id AND (v.LastAcceptedOdometerKm IS NULL OR v.LastAcceptedOdometerKm < f.OdometerKm)
            """, new { id = fuelTransactionId }, tx, cancellationToken: ct));
}
