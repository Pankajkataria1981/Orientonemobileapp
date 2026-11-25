using System.ComponentModel.DataAnnotations;
using Dapper;

namespace Orient.Admin.Data;

public sealed class DepartmentForm
{
    public int? DepartmentID { get; set; }
    [Required, StringLength(30), RegularExpression("^[A-Za-z0-9_\\-]+$", ErrorMessage = "Code: letters, digits, - and _ only")] public string DepartmentCode { get; set; } = "";
    [Required, StringLength(150)] public string DepartmentName { get; set; } = "";
    [StringLength(150)] public string? DepartmentNameHindi { get; set; }
    public int? ParentDepartmentID { get; set; }
    public int? HeadEmployeeID { get; set; }
    public bool IsActive { get; set; } = true;
    public string? ParentName { get; set; }
    public string? HeadName { get; set; }
    public int Employees { get; set; }
}

public sealed class LocationForm
{
    public int? ReportingLocationID { get; set; }
    [Required, StringLength(30), RegularExpression("^[A-Za-z0-9_\\-]+$", ErrorMessage = "Code: letters, digits, - and _ only")] public string LocationCode { get; set; } = "";
    [Required, StringLength(150)] public string LocationName { get; set; } = "";
    [StringLength(150)] public string? LocationNameHindi { get; set; }
    public byte LocationType { get; set; } = 1;
    [StringLength(500)] public string? Address { get; set; }
    [Required, Range(-90, 90)] public decimal? Latitude { get; set; }
    [Required, Range(-180, 180)] public decimal? Longitude { get; set; }
    [Range(10, 10000)] public int RadiusMeters { get; set; } = 200;
    public int? DepartmentID { get; set; }
    public bool IsActive { get; set; } = true;
    public string? DepartmentName { get; set; }
    public int Employees { get; set; }
}

public sealed class OrganisationRepository(Db db)
{
    public async Task<IReadOnlyList<DepartmentForm>> DepartmentsAsync(CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<DepartmentForm>(new CommandDefinition(@"
SELECT d.DepartmentID, d.DepartmentCode, d.DepartmentName, d.DepartmentNameHindi, d.ParentDepartmentID, d.HeadEmployeeID, d.IsActive,
       p.DepartmentName AS ParentName, h.FullName AS HeadName,
       (SELECT COUNT(*) FROM dbo.AppEmployee AS e WHERE e.DepartmentID = d.DepartmentID AND e.IsActive = 1) AS Employees
FROM dbo.AppDepartment AS d LEFT JOIN dbo.AppDepartment AS p ON p.DepartmentID = d.ParentDepartmentID LEFT JOIN dbo.AppEmployee AS h ON h.EmployeeID = d.HeadEmployeeID
ORDER BY d.IsActive DESC, d.DepartmentName", cancellationToken: ct))).ToList();
    }

    public async Task<DepartmentForm?> DepartmentAsync(int id, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return await cn.QuerySingleOrDefaultAsync<DepartmentForm>(new CommandDefinition(
            "SELECT DepartmentID, DepartmentCode, DepartmentName, DepartmentNameHindi, ParentDepartmentID, HeadEmployeeID, IsActive FROM dbo.AppDepartment WHERE DepartmentID = @id",
            new { id }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<LocationForm>> LocationsAsync(bool includeInactive, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<LocationForm>(new CommandDefinition(@"
SELECT l.ReportingLocationID, l.LocationCode, l.LocationName, l.LocationNameHindi, l.LocationType, l.Address, l.Latitude, l.Longitude, l.RadiusMeters,
       l.DepartmentID, d.DepartmentName, l.IsActive,
       (SELECT COUNT(*) FROM dbo.AppEmployeeLocation AS el WHERE el.ReportingLocationID = l.ReportingLocationID) AS Employees
FROM dbo.AppReportingLocation AS l LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = l.DepartmentID
WHERE @includeInactive = 1 OR l.IsActive = 1 ORDER BY l.IsActive DESC, l.LocationName", new { includeInactive }, cancellationToken: ct))).ToList();
    }

    public async Task<LocationForm?> LocationAsync(int id, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return await cn.QuerySingleOrDefaultAsync<LocationForm>(new CommandDefinition(@"
SELECT ReportingLocationID, LocationCode, LocationName, LocationNameHindi, LocationType, Address, Latitude, Longitude, RadiusMeters, DepartmentID, IsActive
FROM dbo.AppReportingLocation WHERE ReportingLocationID = @id", new { id }, cancellationToken: ct));
    }
}
