using Dapper;
using Orient.Admin.Data;
using Orient.Admin.Security;
using Orient.Domain;

namespace Orient.Admin.Services;

/// <summary>
/// Audited attendance corrections (AppAttendanceCorrection). Supported direct corrections: Category and ReportingLocationID
/// (geofence distance is recomputed). Pending requests (e.g. submitted from the app) are approved/rejected here.
/// </summary>
public sealed class AttendanceService(Db db, PortalAudit audit, ICurrentUser me)
{
    public static readonly string[] CorrectableFields = { "Category", "ReportingLocationID" };

    public async Task CorrectAsync(Guid attendanceId, string field, string newValue, string reason, CancellationToken ct)
    {
        if (!CorrectableFields.Contains(field)) throw new ReviewException("This field cannot be corrected.");
        reason = (reason ?? "").Trim();
        if (reason.Length < 5) throw new ReviewException("A correction reason (at least 5 characters) is required.");

        await db.InTransactionAsync(async (cn, tx) =>
        {
            var a = await AttendanceRepository.GetAsync(cn, tx, attendanceId, ct) ?? throw new ReviewException("Attendance not found.");
            if (a.EmployeeID == me.EmployeeId) throw new ReviewException("You cannot correct your own attendance.");
            var oldValue = field == "Category" ? a.Category.ToString() : a.ReportingLocationID?.ToString();
            await ApplyAsync(cn, tx, a, field, newValue, ct);
            var correctionId = await cn.ExecuteScalarAsync<long>(new CommandDefinition(@"
INSERT dbo.AppAttendanceCorrection (AttendanceID, EmployeeID, CorrectionDateLocal, CorrectionType, FieldName, OldValue, NewValue, Reason, Status,
                                    RequestedByEmployeeID, DecidedByEmployeeID, DecidedUtc, DecisionRemarks)
VALUES (@attendanceId, @emp, @date, @type, @field, @oldValue, @newValue, @reason, 2, @me, @me, SYSUTCDATETIME(), N'Applied by reviewer in portal');
SELECT CAST(SCOPE_IDENTITY() AS BIGINT);",
                new { attendanceId, emp = a.EmployeeID, date = a.AttendanceDateLocal, type = field == "Category" ? "WrongCategory" : "Other", field, oldValue, newValue, reason, me = me.EmployeeId },
                tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "AttendanceCorrected", "AppAttendance", attendanceId,
                new { Field = field, Value = oldValue }, new { Field = field, Value = newValue, Reason = reason, CorrectionId = correctionId }, ct);
        }, ct);
    }

    public async Task DecideAsync(long correctionId, bool approve, string remarks, Func<int, Task<bool>> inScope, CancellationToken ct)
    {
        remarks = (remarks ?? "").Trim();
        if (remarks.Length < 3) throw new ReviewException("Decision remarks are required.");
        await db.InTransactionAsync(async (cn, tx) =>
        {
            var c = await cn.QuerySingleOrDefaultAsync<CorrectionRow>(new CommandDefinition(
                "SELECT AttendanceCorrectionID, AttendanceID, EmployeeID, CorrectionDateLocal, CorrectionType, FieldName, OldValue, NewValue, Reason, Status, RequestedUtc FROM dbo.AppAttendanceCorrection WITH (UPDLOCK) WHERE AttendanceCorrectionID = @correctionId",
                new { correctionId }, tx, cancellationToken: ct)) ?? throw new ReviewException("Correction request not found.");
            if (!await inScope(c.EmployeeID)) throw new ReviewException("This request is outside your data scope.");
            if (c.Status != 1) throw new ReviewException("This request has already been decided.");
            if (c.EmployeeID == me.EmployeeId) throw new ReviewException("You cannot decide your own correction request.");

            if (approve && c.AttendanceID is not null && c.FieldName is not null && CorrectableFields.Contains(c.FieldName) && c.NewValue is not null)
            {
                var a = await AttendanceRepository.GetAsync(cn, tx, c.AttendanceID.Value, ct) ?? throw new ReviewException("Attendance not found.");
                await ApplyAsync(cn, tx, a, c.FieldName, c.NewValue, ct);
            }
            await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppAttendanceCorrection SET Status = @status, DecidedByEmployeeID = @me, DecidedUtc = SYSUTCDATETIME(), DecisionRemarks = @remarks
WHERE AttendanceCorrectionID = @correctionId", new { status = (byte)(approve ? 2 : 3), me = me.EmployeeId, remarks, correctionId }, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, approve ? "AttendanceCorrectionApproved" : "AttendanceCorrectionRejected", "AppAttendanceCorrection", correctionId,
                new { Status = "Pending" }, new { Status = approve ? "Approved" : "Rejected", Remarks = remarks, c.FieldName, c.NewValue, c.AttendanceID }, ct);
        }, ct);
    }

    private static async Task ApplyAsync(System.Data.IDbConnection cn, System.Data.IDbTransaction tx, AttendanceDetail a, string field, string newValue, CancellationToken ct)
    {
        if (field == "Category")
        {
            if (!byte.TryParse(newValue, out var cat) || cat is < 1 or > 5) throw new ReviewException("Invalid category.");
            await cn.ExecuteAsync(new CommandDefinition("UPDATE dbo.AppAttendance SET Category = @cat, UpdatedUtc = SYSUTCDATETIME() WHERE AttendanceID = @id",
                new { cat, id = a.AttendanceID }, tx, cancellationToken: ct));
            return;
        }
        if (!int.TryParse(newValue, out var locId)) throw new ReviewException("Invalid reporting location.");
        var loc = await cn.QuerySingleOrDefaultAsync<(decimal Lat, decimal Lon, int Radius)>(new CommandDefinition(
            "SELECT Latitude, Longitude, RadiusMeters FROM dbo.AppReportingLocation WHERE ReportingLocationID = @locId AND IsActive = 1", new { locId }, tx, cancellationToken: ct));
        if (loc == default) throw new ReviewException("Reporting location not found.");
        decimal? distance = null; bool? inside = null;
        if (a.Latitude is not null && a.Longitude is not null)
        {
            var d = GeoMath.DistanceMeters((double)a.Latitude, (double)a.Longitude, (double)loc.Lat, (double)loc.Lon);
            distance = Math.Round((decimal)d, 2);
            inside = d <= loc.Radius;
        }
        await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppAttendance SET ReportingLocationID = @locId, DistanceFromLocationMeters = @distance, InsideGeofence = @inside, UpdatedUtc = SYSUTCDATETIME()
WHERE AttendanceID = @id", new { locId, distance, inside, id = a.AttendanceID }, tx, cancellationToken: ct));
    }
}
