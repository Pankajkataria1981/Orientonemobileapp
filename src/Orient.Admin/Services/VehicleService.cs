using Dapper;
using Orient.Admin.Data;
using Orient.Admin.Security;
using Orient.Domain;
using Orient.Infrastructure.Core;

namespace Orient.Admin.Services;

/// <summary>Vehicle master (normalised registration is unique) and vehicle ↔ employee assignments. Audited.</summary>
public sealed class VehicleService(Db db, PortalAudit audit, ICurrentUser me, IScopeResolver scopes)
{
    public async Task<int> SaveAsync(VehicleForm f, CancellationToken ct)
    {
        var norm = VehicleNumber.Normalize(f.RegistrationNumber);
        if (norm.Length < 4) throw new ReviewException("Registration number is too short.");
        if (f.VehicleType is not null && !VehicleForm.Types.Contains(f.VehicleType)) throw new ReviewException("Invalid vehicle type.");
        // Fuel set: at least one; a vehicle may be bi-fuel Petrol+CNG, but Diesel is single-fuel only (never combined).
        var allowedBits = f.ComputeAllowedBits();
        if (allowedBits == 0) throw new ReviewException("Select at least one fuel type.");
        if (f.AllowDiesel && (f.AllowPetrol || f.AllowCNG)) throw new ReviewException("Diesel cannot be combined with another fuel type.");
        var primaryFuel = f.ComputePrimaryFuelType();
        var display = f.RegistrationNumber.Trim().ToUpperInvariant();
        try
        {
            return await db.InTransactionAsync(async (cn, tx) =>
            {
                var dup = await cn.ExecuteScalarAsync<int?>(new CommandDefinition(
                    "SELECT VehicleID FROM dbo.AppVehicleMaster WHERE RegistrationNormalized = @norm", new { norm }, tx, cancellationToken: ct));
                if (dup is not null && dup != f.VehicleID) throw new ReviewException($"A vehicle with registration {norm} already exists.");
                var p = new { f.VehicleID, display, norm, f.MakeModel, f.VehicleType, FuelType = primaryFuel, AllowedFuelTypes = allowedBits, f.TankCapacity, f.ExpectedEfficiency, f.DepartmentID, f.IsActive, me = me.EmployeeId };
                if (f.VehicleID is null)
                {
                    var id = await cn.ExecuteScalarAsync<int>(new CommandDefinition(@"
INSERT dbo.AppVehicleMaster (RegistrationNumber, RegistrationNormalized, MakeModel, VehicleType, FuelType, AllowedFuelTypes, TankCapacity, ExpectedEfficiency, DepartmentID, IsActive, UpdatedByEmployeeID)
VALUES (@display, @norm, @MakeModel, @VehicleType, @FuelType, @AllowedFuelTypes, @TankCapacity, @ExpectedEfficiency, @DepartmentID, @IsActive, @me);
SELECT CAST(SCOPE_IDENTITY() AS INT);", p, tx, cancellationToken: ct));
                    await audit.WriteAsync(cn, tx, "VehicleCreated", "AppVehicleMaster", id, null, p, ct);
                    return id;
                }
                var old = await cn.QuerySingleOrDefaultAsync<VehicleForm>(new CommandDefinition(
                    "SELECT VehicleID, RegistrationNumber, RegistrationNormalized, MakeModel, VehicleType, FuelType, AllowedFuelTypes, TankCapacity, ExpectedEfficiency, DepartmentID, IsActive FROM dbo.AppVehicleMaster WHERE VehicleID = @VehicleID",
                    new { f.VehicleID }, tx, cancellationToken: ct)) ?? throw new ReviewException("Vehicle not found.");
                await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppVehicleMaster SET RegistrationNumber = @display, RegistrationNormalized = @norm, MakeModel = @MakeModel, VehicleType = @VehicleType,
       FuelType = @FuelType, AllowedFuelTypes = @AllowedFuelTypes, TankCapacity = @TankCapacity, ExpectedEfficiency = @ExpectedEfficiency, DepartmentID = @DepartmentID, IsActive = @IsActive,
       UpdatedUtc = SYSUTCDATETIME(), UpdatedByEmployeeID = @me
WHERE VehicleID = @VehicleID", p, tx, cancellationToken: ct));
                await audit.WriteAsync(cn, tx, "VehicleUpdated", "AppVehicleMaster", f.VehicleID,
                    new { old.RegistrationNumber, old.RegistrationNormalized, old.MakeModel, old.VehicleType, old.FuelType, old.AllowedFuelTypes, old.TankCapacity, old.ExpectedEfficiency, old.DepartmentID, old.IsActive }, p, ct);
                return f.VehicleID.Value;
            }, ct);
        }
        catch (Exception ex) when (SqlErrorClassifier.IsUniqueViolation(ex))
        {
            throw new ReviewException($"A vehicle with registration {norm} already exists.");
        }
    }

    public async Task AssignAsync(int vehicleId, int employeeId, DateTime from, DateTime? to, bool isPrimary, CancellationToken ct)
    {
        if (to is not null && to < from) throw new ReviewException("The end date must be on or after the start date.");
        await db.InTransactionAsync(async (cn, tx) =>
        {
            var id = await cn.ExecuteScalarAsync<int>(new CommandDefinition(@"
INSERT dbo.AppVehicleAssignment (VehicleID, EmployeeID, FromDateLocal, ToDateLocal, IsPrimary, AssignedByEmployeeID)
VALUES (@vehicleId, @employeeId, @from, @to, @isPrimary, @me); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new { vehicleId, employeeId, from = from.Date, to = to?.Date, isPrimary, me = me.EmployeeId }, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "VehicleAssigned", "AppVehicleAssignment", id, null, new { vehicleId, employeeId, From = from.Date, To = to?.Date, isPrimary }, ct);
        }, ct);
    }

    public async Task EndAssignmentAsync(int assignmentId, DateTime toDate, CancellationToken ct)
    {
        await db.InTransactionAsync(async (cn, tx) =>
        {
            var old = await cn.QuerySingleOrDefaultAsync<(int VehicleID, int EmployeeID, DateTime From, DateTime? To)>(new CommandDefinition(
                "SELECT VehicleID, EmployeeID, FromDateLocal, ToDateLocal FROM dbo.AppVehicleAssignment WHERE VehicleAssignmentID = @assignmentId",
                new { assignmentId }, tx, cancellationToken: ct));
            if (old == default) throw new ReviewException("Assignment not found.");
            // Security review L-04: the assigned employee must be inside the caller's data scope.
            if (!await scopes.CanAccessEmployeeAsync(old.EmployeeID, ct)) throw new ReviewException("This assignment is outside your data scope.");
            if (toDate.Date < old.From) throw new ReviewException("The end date cannot be before the start date.");
            await cn.ExecuteAsync(new CommandDefinition("UPDATE dbo.AppVehicleAssignment SET ToDateLocal = @to WHERE VehicleAssignmentID = @assignmentId",
                new { to = toDate.Date, assignmentId }, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "VehicleAssignmentEnded", "AppVehicleAssignment", assignmentId, new { old.To }, new { To = toDate.Date }, ct);
        }, ct);
    }
}
