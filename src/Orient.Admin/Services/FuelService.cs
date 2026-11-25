using System.Globalization;
using Dapper;
using Orient.Admin.Data;
using Orient.Admin.Security;
using Orient.Domain;

namespace Orient.Admin.Services;

/// <summary>
/// Reviewer corrections of final fuel values (CorrectionStage 'Review'): updates the final value, sets &lt;Field&gt;Corrected,
/// reason and Source = Manual, recomputes ComputedAmount / AmountDifference, writes AppFuelCorrectionAudit and the audit chain.
/// </summary>
public sealed class FuelService(Db db, PortalAudit audit, ICurrentUser me)
{
    public static readonly string[] Fields = { "VehicleNumber", "Odometer", "Rate", "Quantity", "Amount", "BillNumber" };

    public async Task CorrectAsync(Guid id, string field, string value, string reason, CancellationToken ct)
    {
        if (!Fields.Contains(field)) throw new ReviewException("This field cannot be corrected.");
        reason = (reason ?? "").Trim();
        if (reason.Length < 5) throw new ReviewException("A correction reason (at least 5 characters) is required.");
        value = (value ?? "").Trim();

        object newValue;
        string setSql;
        switch (field)
        {
            case "Odometer":
                if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var km) || km < 0) throw new ReviewException("Odometer must be a whole number of km.");
                newValue = km; setSql = "OdometerKm = @v, OdometerCorrected = 1, OdometerCorrectionReason = @reason, OdometerSource = 3"; break;
            case "Rate":
            case "Quantity":
            case "Amount":
                if (!decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var dec) || dec <= 0) throw new ReviewException("Enter a positive number (dot as decimal separator).");
                newValue = dec;
                var col = field == "Amount" ? "Amount" : field;
                setSql = $"{col} = @v, {field}Corrected = 1, {field}CorrectionReason = @reason, {field}Source = 3"; break;
            case "VehicleNumber":
                if (!VehicleNumber.LooksValid(value)) throw new ReviewException("This does not look like a valid registration number.");
                newValue = value.ToUpperInvariant();
                setSql = "VehicleNumber = @v, VehicleNumberNormalized = @norm, VehicleNumberCorrected = 1, VehicleNumberCorrectionReason = @reason, VehicleNumberSource = 3, " +
                         "VehicleID = (SELECT VehicleID FROM dbo.AppVehicleMaster WHERE RegistrationNormalized = @norm)"; break;
            default:
                if (value.Length is 0 or > 50) throw new ReviewException("Enter the bill number.");
                newValue = value;
                setSql = "BillNumber = @v, BillNumberNormalized = @norm, BillNumberCorrected = 1, BillNumberCorrectionReason = @reason, BillNumberSource = 3"; break;
        }
        var norm = field == "VehicleNumber" ? VehicleNumber.Normalize(value) : new string(value.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());

        await db.InTransactionAsync(async (cn, tx) =>
        {
            var old = await cn.QuerySingleOrDefaultAsync(new CommandDefinition(@"
SELECT EmployeeID, VehicleNumber, VehicleNumberDetected, OdometerKm, OdometerDetected, Rate, RateDetected, Quantity, QuantityDetected,
       Amount, AmountDetected, BillNumber, BillNumberDetected
FROM dbo.AppFuelTransaction WITH (UPDLOCK) WHERE FuelTransactionID = @id", new { id }, tx, cancellationToken: ct))
                ?? throw new ReviewException("Fuel transaction not found.");
            if ((int)old.EmployeeID == me.EmployeeId) throw new ReviewException("You cannot correct your own fuel entry.");
            var d = (IDictionary<string, object?>)old;
            var oldValue = Convert.ToString(field switch { "Odometer" => d["OdometerKm"], _ => d[field] }, CultureInfo.InvariantCulture);
            var detected = Convert.ToString(d[field + "Detected"], CultureInfo.InvariantCulture);

            await cn.ExecuteAsync(new CommandDefinition($@"
UPDATE dbo.AppFuelTransaction SET {setSql}, UpdatedUtc = SYSUTCDATETIME() WHERE FuelTransactionID = @id;
UPDATE dbo.AppFuelTransaction SET ComputedAmount = CAST(Rate * Quantity AS DECIMAL(12,2)), AmountDifference = CAST(Rate * Quantity - Amount AS DECIMAL(12,2))
WHERE FuelTransactionID = @id;
INSERT dbo.AppFuelCorrectionAudit (FuelTransactionID, FieldName, DetectedValue, OldValue, NewValue, Reason, CorrectionStage, CorrectedByEmployeeID)
VALUES (@id, @field, @detected, @oldValue, @newText, @reason, 'Review', @me);",
                new { id, v = newValue, norm, reason, field, detected, oldValue, newText = Convert.ToString(newValue, CultureInfo.InvariantCulture), me = me.EmployeeId },
                tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "FuelValueCorrected", "AppFuelTransaction", id,
                new { Field = field, Value = oldValue, Detected = detected }, new { Field = field, Value = newValue, Reason = reason }, ct);
        }, ct);
    }
}
