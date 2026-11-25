using Dapper;

namespace Orient.Admin.Data;

public sealed class TimelineRow
{
    public long ActivityID { get; set; }
    public short ActivityType { get; set; }
    public DateTime OccurredUtc { get; set; }
    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }
    public byte? ReferenceType { get; set; }
    public Guid? ReferenceID { get; set; }
    public string Summary { get; set; } = "";
    public byte? VerificationStatus { get; set; }
    public int EvidenceCount { get; set; }
    public string? ReferenceTitle { get; set; }
    public List<EvidenceBrief> Evidence { get; } = new();
}

public sealed class EvidenceBrief
{
    public Guid EvidenceID { get; set; }
    public byte OwnerType { get; set; }
    public Guid OwnerID { get; set; }
    public byte Kind { get; set; }
    public string ContentType { get; set; } = "";
    public DateTime CapturedUtc { get; set; }
    public DateTime? ReceivedUtc { get; set; }
    public byte? FacesDetected { get; set; }
    public byte? ServerFacesDetected { get; set; }
    public Guid? DuplicateOfEvidenceID { get; set; }
    public byte RetentionStatus { get; set; }
    public bool IsImage => ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
}

public sealed class ActivityRepository(Db db)
{
    public async Task<IReadOnlyList<TimelineRow>> TimelineAsync(int employeeId, DateTime dateLocal, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        using var multi = await cn.QueryMultipleAsync(new CommandDefinition(@"
SELECT t.ActivityID, t.ActivityType, t.OccurredUtc, t.Latitude, t.Longitude, t.ReferenceType, t.ReferenceID, t.Summary,
       COALESCE(a.VerificationStatus, v.VerificationStatus, f.VerificationStatus, t.VerificationStatus) AS VerificationStatus, t.EvidenceCount,
       COALESCE(CASE a.AttendanceType WHEN 1 THEN N'Check-in' WHEN 2 THEN N'Check-out' END + ISNULL(N' · ' + rl.LocationName, N''),
                v.PartyName, f.VehicleNumber + N' · ' + ISNULL(f.FuelStationName, N'')) AS ReferenceTitle
FROM dbo.AppActivityTimeline AS t
LEFT JOIN dbo.AppAttendance AS a ON t.ReferenceType = 1 AND a.AttendanceID = t.ReferenceID
LEFT JOIN dbo.AppReportingLocation AS rl ON rl.ReportingLocationID = a.ReportingLocationID
LEFT JOIN dbo.AppVisitMaster AS v ON t.ReferenceType = 3 AND v.VisitID = t.ReferenceID
LEFT JOIN dbo.AppFuelTransaction AS f ON t.ReferenceType = 4 AND f.FuelTransactionID = t.ReferenceID
WHERE t.EmployeeID = @employeeId AND t.ActivityDateLocal = @dateLocal
ORDER BY t.OccurredUtc, t.ActivityID;

SELECT ev.EvidenceID, ev.OwnerType, ev.OwnerID, ev.Kind, ev.ContentType, ev.CapturedUtc, ev.ReceivedUtc, ev.FacesDetected,
       ev.ServerFacesDetected, ev.DuplicateOfEvidenceID, ev.RetentionStatus
FROM dbo.AppEvidence AS ev
WHERE ev.EmployeeID = @employeeId
  AND EXISTS (SELECT 1 FROM dbo.AppActivityTimeline AS t WHERE t.EmployeeID = @employeeId AND t.ActivityDateLocal = @dateLocal
              AND t.ReferenceType = ev.OwnerType AND t.ReferenceID = ev.OwnerID)
ORDER BY ev.CapturedUtc;", new { employeeId, dateLocal = dateLocal.Date }, cancellationToken: ct));
        var rows = (await multi.ReadAsync<TimelineRow>()).ToList();
        var evidence = (await multi.ReadAsync<EvidenceBrief>()).ToList();
        foreach (var r in rows.Where(r => r.ReferenceID is not null))
            r.Evidence.AddRange(evidence.Where(e => e.OwnerType == r.ReferenceType && e.OwnerID == r.ReferenceID));
        return rows;
    }

    public async Task<IReadOnlyList<EvidenceBrief>> EvidenceForOwnerAsync(byte ownerType, Guid ownerId, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<EvidenceBrief>(new CommandDefinition(@"
SELECT EvidenceID, OwnerType, OwnerID, Kind, ContentType, CapturedUtc, ReceivedUtc, FacesDetected, ServerFacesDetected, DuplicateOfEvidenceID, RetentionStatus
FROM dbo.AppEvidence WHERE OwnerType = @ownerType AND OwnerID = @ownerId ORDER BY Kind, CapturedUtc",
            new { ownerType, ownerId }, cancellationToken: ct))).ToList();
    }
}
