using Dapper;
using Orient.Admin.Data;
using Orient.Admin.Security;
using Orient.Infrastructure.Core;

namespace Orient.Admin.Services;

/// <summary>Visit type / purpose / party master maintenance (no hard deletes — items are deactivated). Audited.</summary>
public sealed class MasterService(Db db, PortalAudit audit, ICurrentUser me)
{
    public async Task SaveItemAsync(string kind, MasterItemForm f, CancellationToken ct)
    {
        var m = MasterRepository.Map(kind);
        try
        {
            await db.InTransactionAsync(async (cn, tx) =>
            {
                if (f.Id is null)
                {
                    var id = await cn.ExecuteScalarAsync<int>(new CommandDefinition(
                        $"INSERT {m.Table} ({m.Code}, {m.Name}, {m.Hindi}, SortOrder, IsActive) VALUES (@Code, @Name, @NameHindi, @SortOrder, @IsActive); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                        new { Code = f.Code.Trim().ToUpperInvariant(), f.Name, f.NameHindi, f.SortOrder, f.IsActive }, tx, cancellationToken: ct));
                    await audit.WriteAsync(cn, tx, "MasterCreated", m.Table.Replace("dbo.", ""), id, null, f, ct);
                }
                else
                {
                    var old = await cn.QuerySingleOrDefaultAsync<MasterItemForm>(new CommandDefinition(
                        $"SELECT {m.Id} AS Id, {m.Code} AS Code, {m.Name} AS Name, {m.Hindi} AS NameHindi, SortOrder, IsActive FROM {m.Table} WHERE {m.Id} = @Id",
                        new { f.Id }, tx, cancellationToken: ct)) ?? throw new ReviewException("Item not found.");
                    await cn.ExecuteAsync(new CommandDefinition(
                        $"UPDATE {m.Table} SET {m.Code} = @Code, {m.Name} = @Name, {m.Hindi} = @NameHindi, SortOrder = @SortOrder, IsActive = @IsActive, UpdatedUtc = SYSUTCDATETIME() WHERE {m.Id} = @Id",
                        new { f.Id, Code = f.Code.Trim().ToUpperInvariant(), f.Name, f.NameHindi, f.SortOrder, f.IsActive }, tx, cancellationToken: ct));
                    await audit.WriteAsync(cn, tx, "MasterUpdated", m.Table.Replace("dbo.", ""), f.Id, old, f, ct);
                }
            }, ct);
        }
        catch (Exception ex) when (SqlErrorClassifier.IsUniqueViolation(ex))
        {
            throw new ReviewException("This code is already used.");
        }
    }

    public async Task SavePartyAsync(PartyForm f, CancellationToken ct)
    {
        if ((f.Latitude is null) != (f.Longitude is null)) throw new ReviewException("Enter both latitude and longitude, or neither.");
        if (!PartyForm.Types.Contains(f.PartyType)) throw new ReviewException("Invalid party type.");
        await db.InTransactionAsync(async (cn, tx) =>
        {
            var p = new { f.PartyID, f.PartyCode, f.PartyType, PartyName = f.PartyName.Trim(), f.PartyNameHindi, f.ContactPerson, f.ContactPhone, f.Address, f.City,
                          f.Latitude, f.Longitude, f.RadiusMeters, f.DepartmentID, f.IsActive, me = me.EmployeeId };
            if (f.PartyID is null)
            {
                var id = await cn.ExecuteScalarAsync<int>(new CommandDefinition(@"
INSERT dbo.AppPartyMaster (PartyCode, PartyType, PartyName, PartyNameHindi, ContactPerson, ContactPhone, Address, City, Latitude, Longitude, RadiusMeters, DepartmentID, IsActive, CreatedByEmployeeID)
VALUES (@PartyCode, @PartyType, @PartyName, @PartyNameHindi, @ContactPerson, @ContactPhone, @Address, @City, @Latitude, @Longitude, @RadiusMeters, @DepartmentID, @IsActive, @me);
SELECT CAST(SCOPE_IDENTITY() AS INT);", p, tx, cancellationToken: ct));
                await audit.WriteAsync(cn, tx, "PartyCreated", "AppPartyMaster", id, null, p, ct);
            }
            else
            {
                var old = await cn.QuerySingleOrDefaultAsync<PartyForm>(new CommandDefinition(
                    "SELECT PartyID, PartyCode, PartyType, PartyName, ContactPerson, ContactPhone, Address, City, Latitude, Longitude, RadiusMeters, DepartmentID, IsActive FROM dbo.AppPartyMaster WHERE PartyID = @PartyID",
                    new { f.PartyID }, tx, cancellationToken: ct)) ?? throw new ReviewException("Party not found.");
                await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppPartyMaster SET PartyCode = @PartyCode, PartyType = @PartyType, PartyName = @PartyName, PartyNameHindi = @PartyNameHindi,
       ContactPerson = @ContactPerson, ContactPhone = @ContactPhone, Address = @Address, City = @City, Latitude = @Latitude, Longitude = @Longitude,
       RadiusMeters = @RadiusMeters, DepartmentID = @DepartmentID, IsActive = @IsActive, UpdatedUtc = SYSUTCDATETIME()
WHERE PartyID = @PartyID", p, tx, cancellationToken: ct));
                await audit.WriteAsync(cn, tx, "PartyUpdated", "AppPartyMaster", f.PartyID, old, p, ct);
            }
        }, ct);
    }
}
