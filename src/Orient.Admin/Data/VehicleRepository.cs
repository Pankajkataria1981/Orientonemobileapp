using System.ComponentModel.DataAnnotations;
using Dapper;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;

namespace Orient.Admin.Data;

public sealed class VehicleForm
{
    public int? VehicleID { get; set; }
    [Required, StringLength(20), Display(Name = "Registration number")] public string RegistrationNumber { get; set; } = "";
    public string? RegistrationNormalized { get; set; }
    [StringLength(100)] public string? MakeModel { get; set; }
    public string? VehicleType { get; set; }
    [Range(1, 3)] public byte FuelType { get; set; } = 1;
    [Range(0.1, 2000)] public decimal? TankCapacity { get; set; }
    [Range(0.1, 200), Display(Name = "Expected km per unit")] public decimal? ExpectedEfficiency { get; set; }
    public int? DepartmentID { get; set; }
    public bool IsActive { get; set; } = true;
    public long? LastAcceptedOdometerKm { get; set; }
    public DateTime? LastAcceptedOdometerUtc { get; set; }
    public string? DepartmentName { get; set; }
    public string? CurrentDrivers { get; set; }
    public int Total { get; set; }

    public static readonly string[] Types = { "TwoWheeler", "Car", "Van", "Truck", "Other" };
}

public sealed class VehicleAssignmentRow
{
    public int VehicleAssignmentID { get; set; }
    public int EmployeeID { get; set; }
    public string EmployeeName { get; set; } = "";
    public DateTime FromDateLocal { get; set; }
    public DateTime? ToDateLocal { get; set; }
    public bool IsPrimary { get; set; }
    public string? AssignedBy { get; set; }
}

public sealed class OdometerRow
{
    public Guid FuelTransactionID { get; set; }
    public DateTime DeviceCaptureTimeUtc { get; set; }
    public string EmployeeName { get; set; } = "";
    public long OdometerKm { get; set; }
    public long? DistanceSinceLastKm { get; set; }
    public decimal Quantity { get; set; }
    public decimal? EfficiencyKmPerUnit { get; set; }
    public bool OdometerCorrected { get; set; }
    public byte VerificationStatus { get; set; }
}

public sealed class VehicleRepository(Db db)
{
    public async Task<PagedList<VehicleForm>> ListAsync(string? search, bool includeInactive, ListQuery q, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        var rows = await cn.QueryAsync<VehicleForm>(new CommandDefinition(@"
SELECT v.VehicleID, v.RegistrationNumber, v.RegistrationNormalized, v.MakeModel, v.VehicleType, v.FuelType, v.TankCapacity, v.ExpectedEfficiency,
       v.DepartmentID, d.DepartmentName, v.IsActive, v.LastAcceptedOdometerKm, v.LastAcceptedOdometerUtc,
       STUFF((SELECT N', ' + e.FullName FROM dbo.AppVehicleAssignment AS a JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.EmployeeID
              WHERE a.VehicleID = v.VehicleID AND a.FromDateLocal <= CAST(SYSUTCDATETIME() AS DATE) AND (a.ToDateLocal IS NULL OR a.ToDateLocal >= CAST(SYSUTCDATETIME() AS DATE))
              FOR XML PATH(''), TYPE).value('.', 'NVARCHAR(MAX)'), 1, 2, N'') AS CurrentDrivers,
       COUNT(*) OVER () AS Total
FROM dbo.AppVehicleMaster AS v LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = v.DepartmentID
WHERE (@includeInactive = 1 OR v.IsActive = 1) AND (@s IS NULL OR v.RegistrationNormalized LIKE @s OR v.MakeModel LIKE @s)
ORDER BY v.IsActive DESC, v.RegistrationNormalized OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY",
            new { includeInactive, s = string.IsNullOrWhiteSpace(search) ? null : "%" + Orient.Domain.VehicleNumber.Normalize(search) + "%", q.Offset, q.PageSize },
            cancellationToken: ct));
        return PagedList<VehicleForm>.From(rows, q, r => r.Total);
    }

    public async Task<VehicleForm?> GetAsync(int id, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return await cn.QuerySingleOrDefaultAsync<VehicleForm>(new CommandDefinition(@"
SELECT v.VehicleID, v.RegistrationNumber, v.RegistrationNormalized, v.MakeModel, v.VehicleType, v.FuelType, v.TankCapacity, v.ExpectedEfficiency,
       v.DepartmentID, d.DepartmentName, v.IsActive, v.LastAcceptedOdometerKm, v.LastAcceptedOdometerUtc
FROM dbo.AppVehicleMaster AS v LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = v.DepartmentID WHERE v.VehicleID = @id", new { id }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<VehicleAssignmentRow>> AssignmentsAsync(int vehicleId, CancellationToken ct)
    {
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<VehicleAssignmentRow>(new CommandDefinition(@"
SELECT a.VehicleAssignmentID, a.EmployeeID, e.FullName + N' (' + e.EmployeeCode + N')' AS EmployeeName, a.FromDateLocal, a.ToDateLocal, a.IsPrimary, b.FullName AS AssignedBy
FROM dbo.AppVehicleAssignment AS a JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.EmployeeID LEFT JOIN dbo.AppEmployee AS b ON b.EmployeeID = a.AssignedByEmployeeID
WHERE a.VehicleID = @vehicleId ORDER BY a.FromDateLocal DESC", new { vehicleId }, cancellationToken: ct))).ToList();
    }

    /// <summary>Odometer history from fuel transactions of this vehicle (scope-restricted to employees the viewer may see).</summary>
    public async Task<IReadOnlyList<OdometerRow>> OdometerAsync(int vehicleId, DataScope scope, int top, CancellationToken ct)
    {
        var p = scope.AddTo(new DynamicParameters());
        p.Add("vehicleId", vehicleId); p.Add("top", top);
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<OdometerRow>(new CommandDefinition($@"
SELECT TOP (@top) f.FuelTransactionID, f.DeviceCaptureTimeUtc, e.FullName AS EmployeeName, f.OdometerKm, f.DistanceSinceLastKm, f.Quantity,
       f.EfficiencyKmPerUnit, f.OdometerCorrected, f.VerificationStatus
FROM dbo.AppFuelTransaction AS f JOIN dbo.AppEmployee AS e ON e.EmployeeID = f.EmployeeID
WHERE f.VehicleID = @vehicleId AND {scope.Sql("f.EmployeeID")} ORDER BY f.DeviceCaptureTimeUtc DESC", p, cancellationToken: ct))).ToList();
    }
}
