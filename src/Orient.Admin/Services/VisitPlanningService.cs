using System.Data;
using Dapper;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;

namespace Orient.Admin.Services;

/// <summary>Create / edit / reschedule / cancel visit assignments (AppVisitAssignment). Every change is audited.</summary>
public sealed class VisitPlanningService(Db db, PortalAudit audit, ICurrentUser me, PortalTime time)
{
    public async Task<Guid> SaveAsync(AssignmentForm f, CancellationToken ct)
    {
        if ((f.Latitude is null) != (f.Longitude is null)) throw new ReviewException("Enter both latitude and longitude, or neither.");
        var time0 = string.IsNullOrWhiteSpace(f.PlannedTime) ? (TimeSpan?)null : TimeSpan.Parse(f.PlannedTime);

        return await db.InTransactionAsync(async (cn, tx) =>
        {
            // Party master values fill blanks (name, contact, coordinates).
            if (f.PartyId is not null)
            {
                var party = await cn.QuerySingleOrDefaultAsync(new CommandDefinition(
                    "SELECT PartyName, ContactPerson, ContactPhone, Address, Latitude, Longitude FROM dbo.AppPartyMaster WHERE PartyID = @id AND IsActive = 1",
                    new { id = f.PartyId }, tx, cancellationToken: ct)) ?? throw new ReviewException("Party not found.");
                f.PartyName = string.IsNullOrWhiteSpace(f.PartyName) ? (string)party.PartyName : f.PartyName;
                f.ContactPerson ??= (string?)party.ContactPerson;
                f.ContactPhone ??= (string?)party.ContactPhone;
                f.LocationText ??= (string?)party.Address;
                if (f.Latitude is null && party.Latitude is not null) { f.Latitude = (decimal)party.Latitude; f.Longitude = (decimal)party.Longitude; }
            }
            if (string.IsNullOrWhiteSpace(f.PartyName)) throw new ReviewException("Party name is required (or choose a party from the master).");

            if (f.AssignmentId is null)
            {
                if (f.PlannedDate!.Value.Date < time.Today) throw new ReviewException("The planned date cannot be in the past.");
                var id = Guid.NewGuid();
                await cn.ExecuteAsync(new CommandDefinition(@"
INSERT dbo.AppVisitAssignment (AssignmentID, AssignedEmployeeID, AssignedByEmployeeID, VisitTypeID, VisitPurposeID, PartyID, PartyName, ContactPerson,
       ContactPhone, Purpose, LocationText, Latitude, Longitude, PlannedDateLocal, PlannedTimeLocal, Priority, Instructions, ExpectedOutcome, Status)
VALUES (@id, @AssignedEmployeeId, @me, @VisitTypeId, @VisitPurposeId, @PartyId, @PartyName, @ContactPerson, @ContactPhone, @Purpose, @LocationText,
       @Latitude, @Longitude, @PlannedDate, @time0, @Priority, @Instructions, @ExpectedOutcome, 1)",
                    Params(f, new { id, me = me.EmployeeId, time0 }), tx, cancellationToken: ct));
                await audit.WriteAsync(cn, tx, "VisitAssignmentCreated", "AppVisitAssignment", id, null, Snapshot(f), ct);
                return id;
            }

            var old = await LoadAsync(cn, tx, f.AssignmentId.Value, ct) ?? throw new ReviewException("Assignment not found.");
            if (old.Status != 1) throw new ReviewException("Only pending assignments can be edited.");
            await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppVisitAssignment SET AssignedEmployeeID = @AssignedEmployeeId, VisitTypeID = @VisitTypeId, VisitPurposeID = @VisitPurposeId,
       PartyID = @PartyId, PartyName = @PartyName, ContactPerson = @ContactPerson, ContactPhone = @ContactPhone, Purpose = @Purpose,
       LocationText = @LocationText, Latitude = @Latitude, Longitude = @Longitude, PlannedDateLocal = @PlannedDate, PlannedTimeLocal = @time0,
       Priority = @Priority, Instructions = @Instructions, ExpectedOutcome = @ExpectedOutcome, UpdatedUtc = SYSUTCDATETIME(), UpdatedByEmployeeID = @me
WHERE AssignmentID = @AssignmentId AND Status = 1", Params(f, new { me = me.EmployeeId, time0 }), tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "VisitAssignmentUpdated", "AppVisitAssignment", f.AssignmentId, Snapshot(old), Snapshot(f), ct);
            return f.AssignmentId.Value;
        }, ct);
    }

    /// <summary>Marks the assignment Rescheduled and creates a new pending one linked via RescheduledFromAssignmentID.</summary>
    public async Task<Guid> RescheduleAsync(Guid id, DateTime newDate, string? newTime, string reason, CancellationToken ct)
    {
        reason = (reason ?? "").Trim();
        if (reason.Length < 3) throw new ReviewException("A reason is required.");
        if (newDate.Date < time.Today) throw new ReviewException("The new date cannot be in the past.");
        TimeSpan? t = string.IsNullOrWhiteSpace(newTime) ? null : TimeSpan.TryParse(newTime, out var ts) ? ts : throw new ReviewException("Time must be HH:mm.");
        return await db.InTransactionAsync(async (cn, tx) =>
        {
            var old = await LoadAsync(cn, tx, id, ct) ?? throw new ReviewException("Assignment not found.");
            if (old.Status != 1) throw new ReviewException("Only pending assignments can be rescheduled.");
            var newId = Guid.NewGuid();
            await cn.ExecuteAsync(new CommandDefinition(@"
INSERT dbo.AppVisitAssignment (AssignmentID, AssignedEmployeeID, AssignedByEmployeeID, VisitTypeID, VisitPurposeID, PartyID, PartyName, ContactPerson,
       ContactPhone, Purpose, LocationText, Latitude, Longitude, PlannedDateLocal, PlannedTimeLocal, Priority, Instructions, ExpectedOutcome, Status,
       RescheduledFromAssignmentID)
SELECT @newId, AssignedEmployeeID, @me, VisitTypeID, VisitPurposeID, PartyID, PartyName, ContactPerson, ContactPhone, Purpose, LocationText,
       Latitude, Longitude, @newDate, ISNULL(@t, PlannedTimeLocal), Priority, Instructions, ExpectedOutcome, 1, AssignmentID
FROM dbo.AppVisitAssignment WHERE AssignmentID = @id;
UPDATE dbo.AppVisitAssignment SET Status = 4, StatusReason = @reason, UpdatedUtc = SYSUTCDATETIME(), UpdatedByEmployeeID = @me WHERE AssignmentID = @id;",
                new { newId, id, me = me.EmployeeId, newDate = newDate.Date, t, reason }, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "VisitAssignmentRescheduled", "AppVisitAssignment", id,
                new { old.PlannedDate, old.PlannedTime, Status = "Pending" },
                new { Status = "Rescheduled", NewAssignmentId = newId, NewDate = newDate.Date, NewTime = newTime, Reason = reason }, ct);
            return newId;
        }, ct);
    }

    public async Task CancelAsync(Guid id, string reason, CancellationToken ct)
    {
        reason = (reason ?? "").Trim();
        if (reason.Length < 3) throw new ReviewException("A reason is required.");
        await db.InTransactionAsync(async (cn, tx) =>
        {
            var old = await LoadAsync(cn, tx, id, ct) ?? throw new ReviewException("Assignment not found.");
            if (old.Status != 1) throw new ReviewException("Only pending assignments can be cancelled.");
            await cn.ExecuteAsync(new CommandDefinition(
                "UPDATE dbo.AppVisitAssignment SET Status = 5, StatusReason = @reason, UpdatedUtc = SYSUTCDATETIME(), UpdatedByEmployeeID = @me WHERE AssignmentID = @id",
                new { id, reason, me = me.EmployeeId }, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "VisitAssignmentCancelled", "AppVisitAssignment", id, new { Status = "Pending" }, new { Status = "Cancelled", Reason = reason }, ct);
        }, ct);
    }

    private static async Task<AssignmentForm?> LoadAsync(IDbConnection cn, IDbTransaction tx, Guid id, CancellationToken ct)
    {
        var r = await cn.QuerySingleOrDefaultAsync(new CommandDefinition(@"
SELECT AssignmentID, AssignedEmployeeID, VisitTypeID, VisitPurposeID, PartyID, PartyName, PlannedDateLocal, PlannedTimeLocal, Priority, Status
FROM dbo.AppVisitAssignment WITH (UPDLOCK) WHERE AssignmentID = @id", new { id }, tx, cancellationToken: ct));
        if (r is null) return null;
        return new AssignmentForm
        {
            AssignmentId = r.AssignmentID, AssignedEmployeeId = r.AssignedEmployeeID, VisitTypeId = r.VisitTypeID, VisitPurposeId = r.VisitPurposeID,
            PartyId = r.PartyID, PartyName = r.PartyName, PlannedDate = r.PlannedDateLocal,
            PlannedTime = r.PlannedTimeLocal is TimeSpan ts ? ts.ToString(@"hh\:mm") : null, Priority = r.Priority, Status = r.Status
        };
    }

    private static DynamicParameters Params(AssignmentForm f, object extra)
    {
        var p = new DynamicParameters(extra);
        p.Add("AssignmentId", f.AssignmentId); p.Add("AssignedEmployeeId", f.AssignedEmployeeId); p.Add("VisitTypeId", f.VisitTypeId);
        p.Add("VisitPurposeId", f.VisitPurposeId); p.Add("PartyId", f.PartyId); p.Add("PartyName", f.PartyName!.Trim());
        p.Add("ContactPerson", f.ContactPerson); p.Add("ContactPhone", f.ContactPhone); p.Add("Purpose", f.Purpose); p.Add("LocationText", f.LocationText);
        p.Add("Latitude", f.Latitude); p.Add("Longitude", f.Longitude); p.Add("PlannedDate", f.PlannedDate!.Value.Date); p.Add("Priority", f.Priority);
        p.Add("Instructions", f.Instructions); p.Add("ExpectedOutcome", f.ExpectedOutcome);
        return p;
    }

    private static object Snapshot(AssignmentForm f) => new
    {
        f.AssignedEmployeeId, f.VisitTypeId, f.VisitPurposeId, f.PartyId, f.PartyName, f.PlannedDate, f.PlannedTime, f.Priority,
        f.Latitude, f.Longitude, f.LocationText, f.Purpose
    };
}
