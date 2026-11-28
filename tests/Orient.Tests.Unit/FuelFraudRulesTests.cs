using Orient.Application.Rules;
using Orient.Contracts;
using Orient.Domain;

namespace Orient.Tests.Unit;

public class FuelFraudRulesTests
{
    private static readonly DateTime Now = new(2026, 11, 17, 6, 0, 0, DateTimeKind.Utc);

    private static FuelSubmitRequest Request(string rate = "100.00", string qty = "20.000", string amount = "2000.00", string odo = "15400",
        FuelType type = FuelType.Petrol, string vehicle = "DL3CAB1234", bool correctedOdo = false) => new()
    {
        FuelTransactionId = Guid.NewGuid(),
        VehicleNumber = new OcrValue { DetectedText = vehicle, FinalValue = vehicle },
        Odometer = new OcrValue { DetectedText = odo, FinalValue = odo, WasCorrected = correctedOdo, CorrectionReason = correctedOdo ? "glare" : null },
        FuelType = type,
        Rate = new OcrValue { FinalValue = rate },
        Quantity = new OcrValue { FinalValue = qty },
        Amount = new OcrValue { FinalValue = amount },
        BillNumber = new OcrValue { FinalValue = "B-778" },
        DeviceCaptureTimeUtc = Now,
        Location = new GeoFix { Latitude = 28.6139, Longitude = 77.2090, AccuracyMeters = 8, FixTimeUtc = Now },
        Evidence = new[] { new EvidenceRef { EvidenceId = Guid.NewGuid(), Kind = EvidenceKind.FuelSelfie, FacesDetected = 1 } }
    };

    private static VehicleProfile Vehicle(FuelType type = FuelType.Petrol, bool assigned = true, FuelTypeSet? allowed = null) =>
        new(1, "DL3CAB1234", type, allowed ?? FuelMath.BitFor(type), 40m, 15m, assigned, true);

    [Fact]
    public void Bifuel_vehicle_accepts_either_fuel_without_mismatch()
    {
        var biFuel = Vehicle(FuelType.CNG, allowed: FuelTypeSet.Petrol | FuelTypeSet.CNG);
        foreach (var fuel in new[] { FuelType.Petrol, FuelType.CNG })
        {
            var results = FuelFraudRules.Evaluate(new FuelCheckContext { Request = Request(type: fuel), ServerReceivedUtc = Now, Vehicle = biFuel });
            Assert.DoesNotContain(results, r => r.RuleCode == RuleCodes.FuelTypeMismatch && !r.Passed);
        }
    }

    [Fact]
    public void Fuel_not_in_vehicle_allowed_set_is_flagged()
    {
        // Petrol-only vehicle fuelled with CNG.
        var results = FuelFraudRules.Evaluate(new FuelCheckContext
        {
            Request = Request(type: FuelType.CNG), ServerReceivedUtc = Now, Vehicle = Vehicle(FuelType.Petrol, allowed: FuelTypeSet.Petrol)
        });
        Assert.Contains(results, r => r.RuleCode == RuleCodes.FuelTypeMismatch && !r.Passed);
    }

    [Fact]
    public void Clean_transaction_has_no_flags()
    {
        var results = FuelFraudRules.Evaluate(new FuelCheckContext
        {
            Request = Request(),
            ServerReceivedUtc = Now.AddMinutes(1),
            Vehicle = Vehicle(),
            Previous = new PreviousRefill(Now.AddDays(-3), 15100, 20m) // 300 km on 20 L = 15 km/L
        });
        Assert.All(results, r => Assert.True(r.Passed, r.Explanation));
        Assert.Equal(VerificationStatus.Verified, RiskScoring.ToStatus(results));
        Assert.Equal(RiskLevel.None, RiskScoring.ToLevel(RiskScoring.Total(results)));
    }

    [Fact]
    public void Odometer_rollback_is_flagged_high()
    {
        var results = FuelFraudRules.Evaluate(new FuelCheckContext
        {
            Request = Request(odo: "15000"),
            ServerReceivedUtc = Now,
            Vehicle = Vehicle(),
            Previous = new PreviousRefill(Now.AddDays(-2), 15100, 20m)
        });
        var flag = Assert.Single(results, r => r.RuleCode == RuleCodes.OdometerRollback);
        Assert.False(flag.Passed);
        Assert.Contains("LOWER", flag.Explanation);
        Assert.True(RiskScoring.ToLevel(RiskScoring.Total(results)) >= RiskLevel.High);
    }

    [Fact]
    public void Rate_quantity_amount_mismatch_is_flagged_outside_tolerance_only()
    {
        var withinTolerance = FuelFraudRules.Evaluate(new FuelCheckContext { Request = Request(amount: "2000.80"), ServerReceivedUtc = Now, Vehicle = Vehicle(), Tolerance = 1m });
        Assert.DoesNotContain(withinTolerance, r => r.RuleCode == RuleCodes.RateAmountMismatch && !r.Passed);

        var outside = FuelFraudRules.Evaluate(new FuelCheckContext { Request = Request(amount: "2150.00"), ServerReceivedUtc = Now, Vehicle = Vehicle(), Tolerance = 1m });
        Assert.Contains(outside, r => r.RuleCode == RuleCodes.RateAmountMismatch && !r.Passed);
    }

    [Fact]
    public void Quantity_above_tank_capacity_is_flagged()
    {
        var results = FuelFraudRules.Evaluate(new FuelCheckContext { Request = Request(qty: "55.000", amount: "5500.00"), ServerReceivedUtc = Now, Vehicle = Vehicle() });
        Assert.Contains(results, r => r.RuleCode == RuleCodes.QuantityAboveCapacity && !r.Passed);
    }

    [Fact]
    public void Duplicate_receipt_and_identical_pump_photo_are_flagged()
    {
        var results = FuelFraudRules.Evaluate(new FuelCheckContext
        {
            Request = Request(), ServerReceivedUtc = Now, Vehicle = Vehicle(), DuplicateBillNumberCount = 1, PumpImageExactDuplicates = 1
        });
        Assert.Contains(results, r => r.RuleCode == RuleCodes.DuplicateReceipt && !r.Passed);
        Assert.Contains(results, r => r.RuleCode == RuleCodes.IdenticalPumpScreen && !r.Passed);
        Assert.Equal(RiskLevel.RequiresManualReview, RiskScoring.ToLevel(RiskScoring.Total(results)));
    }

    [Fact]
    public void Unassigned_vehicle_and_fuel_type_mismatch_are_flagged()
    {
        var results = FuelFraudRules.Evaluate(new FuelCheckContext
        {
            Request = Request(type: FuelType.Diesel), ServerReceivedUtc = Now, Vehicle = Vehicle(FuelType.Petrol, assigned: false)
        });
        Assert.Contains(results, r => r.RuleCode == RuleCodes.UnauthorizedVehicle);
        Assert.Contains(results, r => r.RuleCode == RuleCodes.FuelTypeMismatch);
    }

    [Fact]
    public void Unknown_vehicle_is_flagged()
    {
        var results = FuelFraudRules.Evaluate(new FuelCheckContext { Request = Request(), ServerReceivedUtc = Now, Vehicle = null });
        Assert.Contains(results, r => r.RuleCode == RuleCodes.UnknownVehicle);
    }

    [Fact]
    public void Frequent_refuel_and_unrealistic_distance_are_flagged()
    {
        var results = FuelFraudRules.Evaluate(new FuelCheckContext
        {
            Request = Request(odo: "16500"), ServerReceivedUtc = Now, Vehicle = Vehicle(),
            Previous = new PreviousRefill(Now.AddHours(-3), 15100, 20m), MaxDailyKm = 600, MinHoursBetweenRefills = 12
        });
        Assert.Contains(results, r => r.RuleCode == RuleCodes.RefuelFrequency);
        Assert.Contains(results, r => r.RuleCode == RuleCodes.UnrealisticDistance);
    }

    [Fact]
    public void Poor_efficiency_is_flagged()
    {
        // 100 km on previous 20 L = 5 km/L vs expected 15 km/L
        var results = FuelFraudRules.Evaluate(new FuelCheckContext
        {
            Request = Request(odo: "15200"), ServerReceivedUtc = Now, Vehicle = Vehicle(),
            Previous = new PreviousRefill(Now.AddDays(-2), 15100, 20m)
        });
        Assert.Contains(results, r => r.RuleCode == RuleCodes.EfficiencyDeviation && !r.Passed);
    }

    [Fact]
    public void Server_ocr_disagreement_and_manual_correction_are_visible()
    {
        var results = FuelFraudRules.Evaluate(new FuelCheckContext
        {
            Request = Request(correctedOdo: true), ServerReceivedUtc = Now, Vehicle = Vehicle(),
            ServerOcrOdometer = 14400, ServerOcrVehicleNumber = "DL3CAB1234"
        });
        Assert.Contains(results, r => r.RuleCode == RuleCodes.OcrDisagreement && r.Explanation.Contains("odometer"));
        Assert.Contains(results, r => r.RuleCode == RuleCodes.ManualCorrection);
    }

    [Fact]
    public void Mock_location_is_flagged()
    {
        var req = Request() with { Location = new GeoFix { Latitude = 28.6, Longitude = 77.2, AccuracyMeters = 5, FixTimeUtc = Now, IsMock = true } };
        var results = FuelFraudRules.Evaluate(new FuelCheckContext { Request = req, ServerReceivedUtc = Now, Vehicle = Vehicle() });
        Assert.Contains(results, r => r.RuleCode == RuleCodes.MockLocation && !r.Passed);
    }

    [Theory]
    [InlineData(0, RiskLevel.None)]
    [InlineData(25, RiskLevel.Low)]
    [InlineData(45, RiskLevel.Medium)]
    [InlineData(65, RiskLevel.High)]
    [InlineData(95, RiskLevel.RequiresManualReview)]
    public void Risk_levels_follow_thresholds(int score, RiskLevel expected) => Assert.Equal(expected, RiskScoring.ToLevel(score));
}
