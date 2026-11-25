using Dapper;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;

namespace Orient.Admin.Data;

public sealed class VisitFilter : ListQuery
{
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public int? DepartmentId { get; set; }
    public int? EmployeeId { get; set; }
    public byte? Status { get; set; }
    public byte? Verification { get; set; }
    public int? VisitTypeId { get; set; }
    public int? PurposeId { get; set; }
    public byte? Outcome { get; set; }
    public string? Party { get; set; }
    public bool FollowUpOnly { get; set; }
}

public sealed class VisitListRow
{
    public Guid VisitID { get; set; }
    public int EmployeeID { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public string? DepartmentName { get; set; }
    public string PartyName { get; set; } = "";
    public string? VisitTypeName { get; set; }
    public string? PurposeName { get; set; }
    public DateTime VisitDateLocal { get; set; }
    public byte Status { get; set; }
    public DateTime? DeviceCheckInUtc { get; set; }
    public DateTime? DeviceCheckOutUtc { get; set; }
    public int? DurationMinutes { get; set; }
    public byte? Outcome { get; set; }
    public bool FollowUpRequired { get; set; }
    public bool Planned { get; set; }
    public decimal? CheckInDistanceFromPlannedMeters { get; set; }
    public byte VerificationStatus { get; set; }
    public byte RiskLevel { get; set; }
    public int RiskScore { get; set; }
    public int Total { get; set; }
}

public sealed class VisitDetail
{
    public Guid VisitID { get; set; }
    public int EmployeeID { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public string? DepartmentName { get; set; }
    public Guid? AssignmentID { get; set; }
    public string? VisitTypeName { get; set; }
    public string? PurposeName { get; set; }
    public string PartyName { get; set; } = "";
    public string? ContactPerson { get; set; }
    public string? ContactPhone { get; set; }
    public string? Purpose { get; set; }
    public string? PlannedLocationText { get; set; }
    public decimal? PlannedLatitude { get; set; }
    public decimal? PlannedLongitude { get; set; }
    public decimal? PartyLatitude { get; set; }
    public decimal? PartyLongitude { get; set; }
    public int? PartyRadiusMeters { get; set; }
    public string? Remarks { get; set; }
    public DateTime VisitDateLocal { get; set; }
    public byte Status { get; set; }
    public DateTime DeviceCreatedUtc { get; set; }
    public DateTime? DeviceCheckInUtc { get; set; }
    public DateTime? ServerCheckInReceivedUtc { get; set; }
    public decimal? CheckInLatitude { get; set; }
    public decimal? CheckInLongitude { get; set; }
    public decimal? CheckInAccuracyMeters { get; set; }
    public bool? CheckInIsMockLocation { get; set; }
    public string? CheckInResolvedAddress { get; set; }
    public bool? CheckInCapturedOffline { get; set; }
    public decimal? CheckInDistanceFromPlannedMeters { get; set; }
    public DateTime? DeviceCheckOutUtc { get; set; }
    public decimal? CheckOutLatitude { get; set; }
    public decimal? CheckOutLongitude { get; set; }
    public decimal? CheckOutAccuracyMeters { get; set; }
    public bool? CheckOutIsMockLocation { get; set; }
    public byte? Outcome { get; set; }
    public string? WorkCompleted { get; set; }
    public bool FollowUpRequired { get; set; }
    public DateTime? FollowUpDateUtc { get; set; }
    public string? NextAction { get; set; }
    public string? CheckOutRemarks { get; set; }
    public int? DurationMinutes { get; set; }
    public byte VerificationStatus { get; set; }
    public int RiskScore { get; set; }
    public byte RiskLevel { get; set; }
    public string? Flags { get; set; }
    public bool? MockLocationAppDetected { get; set; }
    public bool? RootIndicators { get; set; }
    public bool? IsEmulator { get; set; }
}

public sealed class VisitActivityRow
{
    public Guid VisitActivityID { get; set; }
    public DateTime DeviceCapturedUtc { get; set; }
    public string? Notes { get; set; }
    public string? WorkDetails { get; set; }
    public string? ContactDetails { get; set; }
    public string? Checklist { get; set; }
}

public sealed class FollowUpRow
{
    public long FollowUpID { get; set; }
    public string? AssignedTo { get; set; }
    public DateTime? FollowUpDateUtc { get; set; }
    public string? NextAction { get; set; }
    public byte Status { get; set; }
}

public sealed class VisitSummaryRow
{
    public int EmployeeID { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public string? DepartmentName { get; set; }
    public int PlannedAssignments { get; set; }
    public int AssignmentsCompleted { get; set; }
    public int AssignmentsPending { get; set; }
    public int AssignmentsMissed { get; set; }
    public int TotalVisits { get; set; }
    public int Completed { get; set; }
    public int InProgress { get; set; }
    public int UnplannedVisits { get; set; }
    public decimal? AvgDurationMinutes { get; set; }
    public int TotalDurationMinutes { get; set; }
    public int FollowUpsRequired { get; set; }
    public int SuccessfulOutcomes { get; set; }
    public int FlaggedVisits { get; set; }
}

public sealed class VisitRepository(Db db)
{
    private static readonly Dictionary<string, string> Sorts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["date"] = "v.VisitDateLocal", ["checkin"] = "v.DeviceCheckInUtc", ["employee"] = "e.FullName", ["party"] = "v.PartyName",
        ["duration"] = "v.DurationMinutes", ["risk"] = "v.RiskScore", ["status"] = "v.Status"
    };

    public async Task<PagedList<VisitListRow>> ListAsync(VisitFilter f, DataScope scope, CancellationToken ct)
    {
        var p = scope.AddTo(new DynamicParameters(f));
        p.Add("PartyLike", string.IsNullOrWhiteSpace(f.Party) ? null : "%" + f.Party.Trim() + "%");
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<VisitListRow>(new CommandDefinition($@"
SELECT v.VisitID, v.EmployeeID, e.EmployeeCode, e.FullName, d.DepartmentName, v.PartyName, vt.VisitTypeName, vp.PurposeName, v.VisitDateLocal,
       v.Status, v.DeviceCheckInUtc, v.DeviceCheckOutUtc, v.DurationMinutes, v.Outcome, v.FollowUpRequired,
       CAST(CASE WHEN v.AssignmentID IS NULL THEN 0 ELSE 1 END AS BIT) AS Planned, v.CheckInDistanceFromPlannedMeters,
       v.VerificationStatus, v.RiskLevel, v.RiskScore, COUNT(*) OVER () AS Total
FROM dbo.AppVisitMaster AS v
JOIN dbo.AppEmployee AS e ON e.EmployeeID = v.EmployeeID
LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
LEFT JOIN dbo.AppVisitTypeMaster AS vt ON vt.VisitTypeID = v.VisitTypeID
LEFT JOIN dbo.AppVisitPurposeMaster AS vp ON vp.VisitPurposeID = v.VisitPurposeID
WHERE {scope.Sql("v.EmployeeID")}
  AND (@From IS NULL OR v.VisitDateLocal >= @From) AND (@To IS NULL OR v.VisitDateLocal <= @To)
  AND (@DepartmentId IS NULL OR e.DepartmentID = @DepartmentId) AND (@EmployeeId IS NULL OR v.EmployeeID = @EmployeeId)
  AND (@Status IS NULL OR v.Status = @Status) AND (@Verification IS NULL OR v.VerificationStatus = @Verification)
  AND (@VisitTypeId IS NULL OR v.VisitTypeID = @VisitTypeId) AND (@PurposeId IS NULL OR v.VisitPurposeID = @PurposeId)
  AND (@Outcome IS NULL OR v.Outcome = @Outcome) AND (@PartyLike IS NULL OR v.PartyName LIKE @PartyLike)
  AND (@FollowUpOnly = 0 OR v.FollowUpRequired = 1)
ORDER BY {f.OrderBy(Sorts, "v.VisitDateLocal DESC, v.DeviceCheckInUtc DESC")}
OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", p, cancellationToken: ct));
        return PagedList<VisitListRow>.From(rows, f, r => r.Total);
    }

    public async Task<VisitDetail?> GetAsync(Guid id, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return await cn.QuerySingleOrDefaultAsync<VisitDetail>(new CommandDefinition(@"
SELECT v.VisitID, v.EmployeeID, e.EmployeeCode, e.FullName, d.DepartmentName, v.AssignmentID, vt.VisitTypeName, vp.PurposeName, v.PartyName,
       v.ContactPerson, v.ContactPhone, v.Purpose, v.PlannedLocationText, v.PlannedLatitude, v.PlannedLongitude,
       pm.Latitude AS PartyLatitude, pm.Longitude AS PartyLongitude, pm.RadiusMeters AS PartyRadiusMeters, v.Remarks, v.VisitDateLocal, v.Status,
       v.DeviceCreatedUtc, v.DeviceCheckInUtc, v.ServerCheckInReceivedUtc, v.CheckInLatitude, v.CheckInLongitude, v.CheckInAccuracyMeters,
       v.CheckInIsMockLocation, v.CheckInResolvedAddress, v.CheckInCapturedOffline, v.CheckInDistanceFromPlannedMeters,
       v.DeviceCheckOutUtc, v.CheckOutLatitude, v.CheckOutLongitude, v.CheckOutAccuracyMeters, v.CheckOutIsMockLocation,
       v.Outcome, v.WorkCompleted, v.FollowUpRequired, v.FollowUpDateUtc, v.NextAction, v.CheckOutRemarks, v.DurationMinutes,
       v.VerificationStatus, v.RiskScore, v.RiskLevel, v.Flags, v.MockLocationAppDetected, v.RootIndicators, v.IsEmulator
FROM dbo.AppVisitMaster AS v
JOIN dbo.AppEmployee AS e ON e.EmployeeID = v.EmployeeID
LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
LEFT JOIN dbo.AppVisitTypeMaster AS vt ON vt.VisitTypeID = v.VisitTypeID
LEFT JOIN dbo.AppVisitPurposeMaster AS vp ON vp.VisitPurposeID = v.VisitPurposeID
LEFT JOIN dbo.AppPartyMaster AS pm ON pm.PartyID = v.PartyID
WHERE v.VisitID = @id", new { id }, cancellationToken: ct));
    }

    public async Task<(IReadOnlyList<VisitActivityRow> Activities, IReadOnlyList<FollowUpRow> FollowUps)> ExtrasAsync(Guid id, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        using var m = await cn.QueryMultipleAsync(new CommandDefinition(@"
SELECT a.VisitActivityID, a.DeviceCapturedUtc, a.Notes, a.WorkDetails, a.ContactDetails,
       STUFF((SELECT N'; ' + CASE WHEN c.Done = 1 THEN N'✔ ' ELSE N'✘ ' END + c.ItemText + ISNULL(N' (' + c.Remark + N')', N'')
              FROM dbo.AppVisitChecklistResult AS c WHERE c.VisitActivityID = a.VisitActivityID ORDER BY c.ChecklistResultID
              FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, N'') AS Checklist
FROM dbo.AppVisitActivity AS a WHERE a.VisitID = @id ORDER BY a.DeviceCapturedUtc;
SELECT f.FollowUpID, e.FullName AS AssignedTo, f.FollowUpDateUtc, f.NextAction, f.Status
FROM dbo.AppVisitFollowUp AS f LEFT JOIN dbo.AppEmployee AS e ON e.EmployeeID = f.AssignedToEmployeeID WHERE f.VisitID = @id ORDER BY f.CreatedUtc;",
            new { id }, cancellationToken: ct));
        return ((await m.ReadAsync<VisitActivityRow>()).ToList(), (await m.ReadAsync<FollowUpRow>()).ToList());
    }

    /// <summary>usp_Report_VisitSummary, restricted to the viewer's scope (dept passed to the procedure, team/self filtered on rows).</summary>
    public async Task<IReadOnlyList<VisitSummaryRow>> SummaryAsync(DateTime from, DateTime to, int? departmentId, int? employeeId, DataScope scope, CancellationToken ct)
    {
        if (scope.Kind == "dept") departmentId = scope.DepartmentId ?? -1;
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<VisitSummaryRow>(new CommandDefinition("dbo.usp_Report_VisitSummary",
            new { FromLocal = from.Date, ToLocal = to.Date, EmployeeID = employeeId, DepartmentID = departmentId },
            commandType: System.Data.CommandType.StoredProcedure, cancellationToken: ct));
        return rows.Where(r => scope.Kind is "all" or "dept" || scope.Allows(r.EmployeeID, null)).ToList();
    }
}
