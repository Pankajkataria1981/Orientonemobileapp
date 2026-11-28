using System.Globalization;
using Orient.Contracts;
using Orient.Domain;

namespace Orient.Application.Rules;

public sealed record VehicleProfile(int VehicleId, string RegistrationNormalized, FuelType FuelType, FuelTypeSet AllowedFuelTypes, decimal? TankCapacity, decimal? ExpectedKmPerUnit, bool AssignedToEmployee, bool IsActive);

/// <summary>Previous ACCEPTED (not rejected) fuel transaction of the same vehicle, chronologically before this one.</summary>
public sealed record PreviousRefill(DateTime CaptureUtc, long OdometerKm, decimal Quantity);

public sealed record KnownStation(string Name, double Latitude, double Longitude);

public sealed record FuelCheckContext
{
    public required FuelSubmitRequest Request { get; init; }
    public required DateTime ServerReceivedUtc { get; init; }
    public VehicleProfile? Vehicle { get; init; }
    public PreviousRefill? Previous { get; init; }
    /// <summary>Historical average km per unit for this vehicle (accepted transactions); null when not enough history.</summary>
    public decimal? HistoricalKmPerUnit { get; init; }
    /// <summary>Count of refills of this vehicle within FuelMinHoursBetweenRefills before this one.</summary>
    public int RefillsWithinWindow { get; init; }
    public int DuplicateBillNumberCount { get; init; }
    public int PumpImageExactDuplicates { get; init; }
    public int PumpImageNearDuplicates { get; init; }
    public int OtherImageExactDuplicates { get; init; }
    public KnownStation? NearestStation { get; init; }
    public double? NearestStationDistanceMeters { get; init; }

    // Settings
    public decimal Tolerance { get; init; } = 1.00m;
    public int MinHoursBetweenRefills { get; init; } = 12;
    public int MaxDailyKm { get; init; } = 600;
    public int EfficiencyDeviationPct { get; init; } = 35;
    public int StationMaxDistanceMeters { get; init; } = 500;
    public double MinAccuracyMeters { get; init; } = 50;
    public bool RequireSelfie { get; init; } = true;

    // Independent server OCR (null when not yet run / unavailable)
    public string? ServerOcrVehicleNumber { get; init; }
    public decimal? ServerOcrOdometer { get; init; }
    public decimal? ServerOcrRate { get; init; }
    public decimal? ServerOcrQuantity { get; init; }
    public decimal? ServerOcrAmount { get; init; }
}

/// <summary>
/// Vehicle-wise fuel anomaly detection. Every rule explains itself in plain language for the reviewer.
/// Scores add up to a 0-100 risk score; anomalies are flags for review, never conclusions of fraud.
/// </summary>
public static class FuelFraudRules
{
    public static bool TryParseDecimal(string? s, out decimal value) =>
        decimal.TryParse((s ?? "").Replace(",", "").Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out value);

    public static IReadOnlyList<RuleResult> Evaluate(FuelCheckContext c)
    {
        var r = c.Request;
        var results = new List<RuleResult>
        {
            CommonRules.Location(r.Location, c.MinAccuracyMeters),
            CommonRules.Mock(r.Location, r.Signals),
            CommonRules.Device(r.Signals),
            CommonRules.Clock(r.DeviceCaptureTimeUtc, r.Location, c.ServerReceivedUtc, r.CapturedOffline),
            CommonRules.Selfie(r.Evidence.FirstOrDefault(e => e.Kind == EvidenceKind.FuelSelfie), c.RequireSelfie, false)
        };

        TryParseDecimal(r.Rate.FinalValue, out var rate);
        TryParseDecimal(r.Quantity.FinalValue, out var qty);
        TryParseDecimal(r.Amount.FinalValue, out var amount);
        TryParseDecimal(r.Odometer.FinalValue, out var odo);
        var unit = FuelMath.UnitFor(r.FuelType);

        // Vehicle identity
        if (c.Vehicle is null)
            results.Add(RuleResult.Flag(RuleCodes.UnknownVehicle, 40, $"Vehicle '{r.VehicleNumber.FinalValue}' is not in the vehicle master."));
        else
        {
            if (!c.Vehicle.IsActive)
                results.Add(RuleResult.Flag(RuleCodes.UnauthorizedVehicle, 30, $"Vehicle {c.Vehicle.RegistrationNormalized} is marked inactive."));
            if (!c.Vehicle.AssignedToEmployee)
                results.Add(RuleResult.Flag(RuleCodes.UnauthorizedVehicle, 30, $"Vehicle {c.Vehicle.RegistrationNormalized} is not assigned to this employee."));
            // Bi-fuel: the entered type must be in the vehicle's allowed set (legacy rows with no set fall back to the primary FuelType).
            var allowedFuels = c.Vehicle.AllowedFuelTypes == FuelTypeSet.None ? FuelMath.BitFor(c.Vehicle.FuelType) : c.Vehicle.AllowedFuelTypes;
            if (!allowedFuels.HasFlag(FuelMath.BitFor(r.FuelType)))
                results.Add(RuleResult.Flag(RuleCodes.FuelTypeMismatch, 35, $"Vehicle allows {allowedFuels} but {r.FuelType} was entered."));
            if (c.Vehicle.TankCapacity is { } cap && cap > 0)
            {
                if (qty > cap * 1.05m)
                    results.Add(RuleResult.Flag(RuleCodes.QuantityAboveCapacity, 45, $"Quantity {qty:0.###} {unit} exceeds tank capacity {cap:0.##} {unit}."));
                else if (qty > 0 && qty < 0.5m)
                    results.Add(RuleResult.Flag(RuleCodes.AbnormalQuantity, 10, $"Very small quantity {qty:0.###} {unit}."));
            }
        }

        // Arithmetic
        if (rate <= 0 || qty <= 0 || amount <= 0)
            results.Add(RuleResult.Flag(RuleCodes.RateAmountMismatch, 30, "Rate, quantity or amount is missing or not a positive number."));
        else if (!FuelMath.IsConsistent(rate, qty, amount, c.Tolerance, out var diff))
            results.Add(RuleResult.Flag(RuleCodes.RateAmountMismatch, Math.Abs(diff) > amount * 0.05m ? 40 : 20,
                $"Rate {rate:0.00} × quantity {qty:0.###} = {rate * qty:0.00}, but amount is {amount:0.00} (difference {diff:0.00}, tolerance {c.Tolerance:0.00})."));
        else
            results.Add(RuleResult.Pass(RuleCodes.RateAmountMismatch, "Rate × quantity matches amount."));

        // Odometer history
        if (c.Previous is { } prev)
        {
            var distance = (long)odo - prev.OdometerKm;
            var hours = Math.Max(0.0, (r.DeviceCaptureTimeUtc - prev.CaptureUtc).TotalHours);
            if (distance < 0)
                results.Add(RuleResult.Flag(RuleCodes.OdometerRollback, 60, $"Odometer {odo:0} km is LOWER than the previous accepted reading {prev.OdometerKm} km ({prev.CaptureUtc:yyyy-MM-dd})."));
            else
            {
                var days = Math.Max(1.0, Math.Ceiling(hours / 24.0));
                if (distance > c.MaxDailyKm * days)
                    results.Add(RuleResult.Flag(RuleCodes.UnrealisticDistance, 30, $"{distance} km driven in {hours:0} h exceeds the allowed {c.MaxDailyKm} km/day."));

                // Efficiency: distance since last refill / quantity filled LAST time (full-to-full approximation).
                var expected = c.HistoricalKmPerUnit ?? c.Vehicle?.ExpectedKmPerUnit;
                if (expected is > 0 && prev.Quantity > 0 && distance > 0)
                {
                    var eff = distance / prev.Quantity;
                    var deviation = (double)Math.Abs(eff - expected.Value) / (double)expected.Value * 100.0;
                    if (deviation > c.EfficiencyDeviationPct)
                        results.Add(RuleResult.Flag(RuleCodes.EfficiencyDeviation, eff < expected ? 25 : 10,
                            $"Fuel efficiency {eff:0.0} km/{unit} deviates {deviation:0}% from the vehicle's expected {expected:0.0} km/{unit}."));
                }
            }
            if (c.RefillsWithinWindow > 0 || hours < c.MinHoursBetweenRefills)
                results.Add(RuleResult.Flag(RuleCodes.RefuelFrequency, 20, $"Refuelled again after {hours:0.#} h (minimum expected gap {c.MinHoursBetweenRefills} h)."));
        }

        // Receipt / images
        if (c.DuplicateBillNumberCount > 0)
            results.Add(RuleResult.Flag(RuleCodes.DuplicateReceipt, 60, $"Bill number '{r.BillNumber?.FinalValue}' was already submitted {c.DuplicateBillNumberCount} time(s)."));
        if (r.ReceiptDeferred)
            results.Add(RuleResult.Flag(RuleCodes.ReceiptMissing, 5, "Receipt photo deferred — must be attached within the allowed time."));
        if (c.PumpImageExactDuplicates > 0 || c.PumpImageNearDuplicates > 0)
            results.Add(RuleResult.Flag(RuleCodes.IdenticalPumpScreen, c.PumpImageExactDuplicates > 0 ? 60 : 35,
                $"Pump display photo matches {c.PumpImageExactDuplicates} identical and {c.PumpImageNearDuplicates} near-identical earlier photo(s)."));
        if (c.OtherImageExactDuplicates > 0)
            results.Add(RuleResult.Flag(RuleCodes.ImageReuse, 50, $"{c.OtherImageExactDuplicates} evidence photo(s) are byte-identical to earlier submissions."));

        // Location vs known stations
        if (c.NearestStation is not null && c.NearestStationDistanceMeters is { } sd && sd > c.StationMaxDistanceMeters)
            results.Add(RuleResult.Flag(RuleCodes.StationLocationMismatch, 15, $"Nearest known fuel station '{c.NearestStation.Name}' is {sd / 1000:0.0} km away."));

        // Manual corrections (not suspicious by themselves, but visible)
        var corrected = new[] { ("vehicle number", r.VehicleNumber), ("odometer", r.Odometer), ("rate", r.Rate), ("quantity", r.Quantity), ("amount", r.Amount) }
            .Where(x => x.Item2.WasCorrected).Select(x => x.Item1).ToList();
        if (corrected.Count > 0)
            results.Add(RuleResult.Flag(RuleCodes.ManualCorrection, 5 * corrected.Count, "Employee corrected OCR values: " + string.Join(", ", corrected) + "."));

        // Independent server OCR
        var disagreements = new List<string>();
        if (c.ServerOcrVehicleNumber is { Length: > 0 } sv && VehicleNumber.Normalize(sv) != VehicleNumber.Normalize(r.VehicleNumber.FinalValue))
            disagreements.Add($"vehicle {VehicleNumber.Normalize(sv)} vs {VehicleNumber.Normalize(r.VehicleNumber.FinalValue)}");
        if (c.ServerOcrOdometer is { } so && Math.Abs(so - odo) > 1) disagreements.Add($"odometer {so:0} vs {odo:0}");
        if (c.ServerOcrRate is { } sr && Math.Abs(sr - rate) > 0.05m) disagreements.Add($"rate {sr:0.00} vs {rate:0.00}");
        if (c.ServerOcrQuantity is { } sq && Math.Abs(sq - qty) > 0.02m) disagreements.Add($"quantity {sq:0.###} vs {qty:0.###}");
        if (c.ServerOcrAmount is { } sa && Math.Abs(sa - amount) > c.Tolerance) disagreements.Add($"amount {sa:0.00} vs {amount:0.00}");
        if (disagreements.Count > 0)
            results.Add(RuleResult.Flag(RuleCodes.OcrDisagreement, Math.Min(40, 15 * disagreements.Count),
                "Server OCR read different values than submitted: " + string.Join("; ", disagreements) + "."));

        return results;
    }
}
