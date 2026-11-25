using Dapper;
using Orient.Admin.Data;
using Orient.Admin.Security;
using Orient.Domain;

namespace Orient.Admin.Services;

public sealed class ReviewException(string message) : Exception(message);

/// <summary>
/// Reviewer decisions (Verified / Rejected / re-flag) on attendance, visits and fuel transactions.
/// Writes AppApprovalHistory (+ AppVisitApproval for visits), updates the owner row and the timeline, and audits —
/// all in one transaction. Flags are never treated as proof: the reviewer's remarks are mandatory.
/// </summary>
public sealed class ReviewService(Db db, PortalAudit audit, ICurrentUser me)
{
    private static string Table(OwnerType t) => t switch
    {
        OwnerType.Attendance => "dbo.AppAttendance",
        OwnerType.Visit => "dbo.AppVisitMaster",
        OwnerType.Fuel => "dbo.AppFuelTransaction",
        _ => throw new ReviewException("This record type cannot be reviewed.")
    };

    private static string Key(OwnerType t) => t switch
    {
        OwnerType.Attendance => "AttendanceID", OwnerType.Visit => "VisitID", OwnerType.Fuel => "FuelTransactionID", _ => throw new ArgumentOutOfRangeException(nameof(t))
    };

    public async Task ReviewAsync(OwnerType ownerType, Guid id, VerificationStatus decision, string remarks, CancellationToken ct)
    {
        if (decision is not (VerificationStatus.Verified or VerificationStatus.Rejected or VerificationStatus.Flagged))
            throw new ReviewException("Decision must be Verified, Rejected or Flagged.");
        remarks = (remarks ?? "").Trim();
        if (remarks.Length < 3) throw new ReviewException("Remarks are required for every review decision.");
        if (remarks.Length > 1000) remarks = remarks[..1000];

        await db.InTransactionAsync(async (cn, tx) =>
        {
            var table = Table(ownerType);
            var key = Key(ownerType);
            var current = await cn.QuerySingleOrDefaultAsync<(byte Status, int EmployeeID, string? Remarks)>(new CommandDefinition(
                $"SELECT VerificationStatus, EmployeeID, ReviewerRemarks FROM {table} WITH (UPDLOCK, HOLDLOCK) WHERE {key} = @id", new { id }, tx, cancellationToken: ct));
            if (current == default) throw new ReviewException("Record not found.");
            if (current.EmployeeID == me.EmployeeId) throw new ReviewException("You cannot review your own record.");

            await cn.ExecuteAsync(new CommandDefinition($@"
UPDATE {table} SET VerificationStatus = @decision, ReviewedByEmployeeID = @me, ReviewedUtc = SYSUTCDATETIME(), ReviewerRemarks = @remarks, UpdatedUtc = SYSUTCDATETIME()
WHERE {key} = @id;
INSERT dbo.AppApprovalHistory (OwnerType, OwnerID, FromStatus, ToStatus, Remarks, DecidedByEmployeeID)
VALUES (@ownerType, @id, @from, @decision, @remarks, @me);
UPDATE dbo.AppActivityTimeline SET VerificationStatus = @decision, UpdatedUtc = SYSUTCDATETIME() WHERE ReferenceType = @ownerType AND ReferenceID = @id;",
                new { id, decision = (byte)decision, me = me.EmployeeId, remarks, ownerType = (byte)ownerType, from = current.Status }, tx, cancellationToken: ct));

            if (ownerType == OwnerType.Visit)
                await cn.ExecuteAsync(new CommandDefinition(
                    "INSERT dbo.AppVisitApproval (VisitID, Decision, Remarks, DecidedByEmployeeID) VALUES (@id, @decision, @remarks, @me)",
                    new { id, decision = (byte)decision, remarks, me = me.EmployeeId }, tx, cancellationToken: ct));

            await audit.WriteAsync(cn, tx, "Review." + decision, table.Replace("dbo.", ""), id,
                new { VerificationStatus = ((VerificationStatus)current.Status).ToString(), ReviewerRemarks = current.Remarks },
                new { VerificationStatus = decision.ToString(), ReviewerRemarks = remarks, current.EmployeeID }, ct);
        }, ct);
    }
}
