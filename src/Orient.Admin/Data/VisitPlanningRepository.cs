using System.ComponentModel.DataAnnotations;
using Dapper;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;

namespace Orient.Admin.Data;

public sealed class AssignmentFilter : ListQuery
{
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public int? DepartmentId { get; set; }
    public int? EmployeeId { get; set; }
    public byte? Status { get; set; }
}

public sealed class AssignmentRow
{
    public Guid AssignmentID { get; set; }
    public int AssignedEmployeeID { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FullName { get; set; } = "";
    public string? AssignedBy { get; set; }
    public string? VisitTypeName { get; set; }
    public string? PurposeName { get; set; }
    public string PartyName { get; set; } = "";
    public string? LocationText { get; set; }
    public DateTime PlannedDateLocal { get; set; }
    public TimeSpan? PlannedTimeLocal { get; set; }
    public byte Priority { get; set; }
    public byte Status { get; set; }
    public string? StatusReason { get; set; }
    public Guid? VisitID { get; set; }
    public int Total { get; set; }
}

public sealed class AssignmentForm
{
    public Guid? AssignmentId { get; set; }
    [Required, Display(Name = "Employee")] public int? AssignedEmployeeId { get; set; }
    [Required, Display(Name = "Visit type")] public int? VisitTypeId { get; set; }
    public int? VisitPurposeId { get; set; }
    public int? PartyId { get; set; }
    [StringLength(200)] public string? PartyName { get; set; }
    [StringLength(150)] public string? ContactPerson { get; set; }
    [StringLength(20)] public string? ContactPhone { get; set; }
    [StringLength(500)] public string? Purpose { get; set; }
    [StringLength(500)] public string? LocationText { get; set; }
    [Range(-90, 90)] public decimal? Latitude { get; set; }
    [Range(-180, 180)] public decimal? Longitude { get; set; }
    [Required, DataType(DataType.Date), Display(Name = "Planned date")] public DateTime? PlannedDate { get; set; }
    [RegularExpression(@"^([01]\d|2[0-3]):[0-5]\d$", ErrorMessage = "Use HH:mm")] public string? PlannedTime { get; set; }
    [Range(1, 4)] public byte Priority { get; set; } = 2;
    [StringLength(1000)] public string? Instructions { get; set; }
    [StringLength(500)] public string? ExpectedOutcome { get; set; }
    public byte Status { get; set; } = 1;
}

public sealed class VisitPlanningRepository(Db db)
{
    private static readonly Dictionary<string, string> Sorts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["date"] = "s.PlannedDateLocal", ["employee"] = "e.FullName", ["party"] = "s.PartyName", ["priority"] = "s.Priority", ["status"] = "s.Status"
    };

    public async Task<PagedList<AssignmentRow>> ListAsync(AssignmentFilter f, DataScope scope, CancellationToken ct)
    {
        var p = scope.AddTo(new DynamicParameters(f));
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<AssignmentRow>(new CommandDefinition($@"
SELECT s.AssignmentID, s.AssignedEmployeeID, e.EmployeeCode, e.FullName, b.FullName AS AssignedBy, vt.VisitTypeName, vp.PurposeName,
       s.PartyName, s.LocationText, s.PlannedDateLocal, s.PlannedTimeLocal, s.Priority, s.Status, s.StatusReason, s.VisitID, COUNT(*) OVER () AS Total
FROM dbo.AppVisitAssignment AS s
JOIN dbo.AppEmployee AS e ON e.EmployeeID = s.AssignedEmployeeID
LEFT JOIN dbo.AppEmployee AS b ON b.EmployeeID = s.AssignedByEmployeeID
LEFT JOIN dbo.AppVisitTypeMaster AS vt ON vt.VisitTypeID = s.VisitTypeID
LEFT JOIN dbo.AppVisitPurposeMaster AS vp ON vp.VisitPurposeID = s.VisitPurposeID
WHERE {scope.Sql("s.AssignedEmployeeID")}
  AND (@From IS NULL OR s.PlannedDateLocal >= @From) AND (@To IS NULL OR s.PlannedDateLocal <= @To)
  AND (@DepartmentId IS NULL OR e.DepartmentID = @DepartmentId) AND (@EmployeeId IS NULL OR s.AssignedEmployeeID = @EmployeeId)
  AND (@Status IS NULL OR s.Status = @Status)
ORDER BY {f.OrderBy(Sorts, "s.PlannedDateLocal DESC, s.PlannedTimeLocal")}
OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY", p, cancellationToken: ct));
        return PagedList<AssignmentRow>.From(rows, f, r => r.Total);
    }

    public async Task<AssignmentForm?> GetFormAsync(Guid id, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        var r = await cn.QuerySingleOrDefaultAsync(new CommandDefinition(@"
SELECT AssignmentID, AssignedEmployeeID, VisitTypeID, VisitPurposeID, PartyID, PartyName, ContactPerson, ContactPhone, Purpose, LocationText,
       Latitude, Longitude, PlannedDateLocal, PlannedTimeLocal, Priority, Instructions, ExpectedOutcome, Status
FROM dbo.AppVisitAssignment WHERE AssignmentID = @id", new { id }, cancellationToken: ct));
        if (r is null) return null;
        return new AssignmentForm
        {
            AssignmentId = r.AssignmentID, AssignedEmployeeId = r.AssignedEmployeeID, VisitTypeId = r.VisitTypeID, VisitPurposeId = r.VisitPurposeID,
            PartyId = r.PartyID, PartyName = r.PartyName, ContactPerson = r.ContactPerson, ContactPhone = r.ContactPhone, Purpose = r.Purpose,
            LocationText = r.LocationText, Latitude = r.Latitude, Longitude = r.Longitude, PlannedDate = r.PlannedDateLocal,
            PlannedTime = r.PlannedTimeLocal is TimeSpan ts ? ts.ToString(@"hh\:mm") : null, Priority = r.Priority,
            Instructions = r.Instructions, ExpectedOutcome = r.ExpectedOutcome, Status = r.Status
        };
    }
}
