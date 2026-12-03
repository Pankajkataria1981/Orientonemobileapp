using System.Linq;
using Orient.Mobile.Core.Ocr;
using Xunit;

namespace Orient.Tests.Unit;

/// <summary>
/// Regression for the DL10CK2977 fuel entry: the odometer 146727 was saved as 14672 because OCR split the last
/// digit ("14672 7") and the parser treated the space as a decimal point, dropping the real units digit.
/// A space is digit grouping; only a decimal point marks tenths.
/// </summary>
public class OdometerParserTests
{
    private static string? Best(params string[] lines)
        => OdometerParser.Parse(lines.Select(t => new OcrLine(t, 0.9)).ToArray()).FirstOrDefault()?.Value;

    [Fact]
    public void Space_before_last_digit_is_not_a_decimal_point()
        => Assert.Equal("146727", Best("14672 7 km")); // the reported bug

    [Fact]
    public void Space_grouped_digits_are_joined()
        => Assert.Equal("146727", Best("146 727"));

    [Fact]
    public void Contiguous_reading_is_kept_whole()
        => Assert.Equal("146727", Best("146727 KM"));

    [Fact]
    public void Decimal_point_tenths_are_dropped()
        => Assert.Equal("45210", Best("45210.7"));

    [Fact]
    public void Longest_plausible_number_wins()
        => Assert.Equal("146727", Best("ODO 146727", "TRIP 123"));

    [Fact]
    public void Trip_lines_are_ignored()
        => Assert.DoesNotContain(OdometerParser.Parse(new[] { new OcrLine("TRIP 1234", 0.9) }), c => c.Value == "1234");
}

/// <summary>
/// Plate OCR correction against the company vehicle master. Regression for the DL10CK2977 entry read as "OL10CK2977":
/// when the real plate is in the fleet, a single-character OCR slip is snapped to it; ambiguous reads are left alone.
/// </summary>
public class PlateParserTests
{
    private static PlateParseResult Parse(string text, IReadOnlyDictionary<string, int>? assigned = null, IReadOnlySet<string>? fleet = null)
        => PlateParser.Parse(new[] { new OcrLine(text, 0.9) }, assigned, fleet);

    [Fact]
    public void Corrects_single_char_toward_fleet_master()
    {
        var fleet = new HashSet<string> { "DL10CK2977" };
        var r = Parse("OL10CK2977", fleet: fleet);          // O misread for D
        Assert.Equal("DL10CK2977", r.Best?.Value);
        Assert.Null(r.MatchedVehicleId);                     // in fleet but not assigned to this driver
    }

    [Fact]
    public void Keeps_exact_fleet_plate()
    {
        var fleet = new HashSet<string> { "DL10CK2977" };
        Assert.Equal("DL10CK2977", Parse("DL10CK2977", fleet: fleet).Best?.Value);
    }

    [Fact]
    public void Does_not_snap_when_two_fleet_plates_are_equally_close()
    {
        var fleet = new HashSet<string> { "DL10CK2977", "DL10CK2971" };
        var r = Parse("DL10CK297", fleet: fleet);            // one edit from both -> ambiguous
        Assert.NotEqual("DL10CK2977", r.Best?.Value);
        Assert.NotEqual("DL10CK2971", r.Best?.Value);
    }

    [Fact]
    public void Assigned_vehicle_takes_priority_and_sets_id()
    {
        var assigned = new Dictionary<string, int> { ["DL10CK2977"] = 42 };
        var fleet = new HashSet<string> { "DL10CK2977" };
        Assert.Equal(42, Parse("DL10CK2977", assigned, fleet).MatchedVehicleId);
    }

    [Fact]
    public void Joins_two_line_plate_in_reading_order()
    {
        var fleet = new HashSet<string> { "DL10CK2977" };
        var lines = new[] { new OcrLine("DL10", 0.9, Top: 10), new OcrLine("CK2977", 0.9, Top: 100) };
        Assert.Equal("DL10CK2977", PlateParser.Parse(lines, fleetPlates: fleet).Best?.Value);
    }

    [Fact]
    public void Orders_two_line_plate_top_to_bottom_when_recogniser_returns_them_reversed()
    {
        // ML Kit can return the bottom line first; without position-ordering this joins as "CK2977 DL10" and fails.
        var fleet = new HashSet<string> { "DL10CK2977" };
        var lines = new[] { new OcrLine("CK2977", 0.9, Top: 100), new OcrLine("DL10", 0.9, Top: 10) };
        Assert.Equal("DL10CK2977", PlateParser.Parse(lines, fleetPlates: fleet).Best?.Value);
    }

    [Fact]
    public void Reads_commercial_two_line_plate_like_DL1LAF2607()
    {
        // The reported truck plate: "DL1LA" stacked over "F2607" (returned bottom-first).
        var fleet = new HashSet<string> { "DL1LAF2607" };
        var lines = new[] { new OcrLine("F2607", 0.95, Top: 220), new OcrLine("DL1LA", 0.95, Top: 120) };
        Assert.Equal("DL1LAF2607", PlateParser.Parse(lines, fleetPlates: fleet).Best?.Value);
    }

    [Fact]
    public void Ignores_IND_row_above_a_two_line_plate()
    {
        var fleet = new HashSet<string> { "DL10CK2977" };
        var lines = new[]
        {
            new OcrLine("IND", 0.9, Top: 0),
            new OcrLine("DL10", 0.9, Top: 60),
            new OcrLine("CK2977", 0.9, Top: 120)
        };
        Assert.Equal("DL10CK2977", PlateParser.Parse(lines, fleetPlates: fleet).Best?.Value);
    }

    [Fact]
    public void Single_line_car_plate_is_unaffected_by_ordering()
    {
        var fleet = new HashSet<string> { "DL10CK2977" };
        Assert.Equal("DL10CK2977", PlateParser.Parse(new[] { new OcrLine("DL10CK2977", 0.95, Top: 40) }, fleetPlates: fleet).Best?.Value);
    }

    [Fact]
    public void Reads_two_line_motorcycle_plate_like_DL3SFU1022()
    {
        // Reported bike misread: the full plate "DL3S" over "FU1022" was collapsed to the 6-char bottom fragment
        // ("TU1022"). With both lines positioned, the joined full plate (10 chars) must win over any short fragment.
        var lines = new[] { new OcrLine("DL3S", 0.9, Top: 10), new OcrLine("FU1022", 0.9, Top: 100) };
        Assert.Equal("DL3SFU1022", PlateParser.Parse(lines).Best?.Value);
    }

    [Fact]
    public void Prefers_full_plate_over_short_fragment_when_both_are_valid()
    {
        // A loose bottom-line fragment on its own ("FU1022") is a valid-looking short plate; the stacked full read must
        // still be chosen so a scooter plate is not silently saved as its last group only.
        var lines = new[] { new OcrLine("DL3S", 0.9, Top: 10), new OcrLine("FU1022", 0.9, Top: 100) };
        var r = PlateParser.Parse(lines);
        Assert.Equal("DL3SFU1022", r.Best?.Value);
        Assert.True(r.Best!.Value.Length > "FU1022".Length);
    }
}

/// <summary>
/// Receipt OCR. Regression for the bill that read its station as the fuel-type line ("Fuel :E20 PETROL") and failed
/// to read the bill number: the station must resolve to the brand/outlet, never a receipt field line.
/// </summary>
public class ReceiptParserTests
{
    private static ReceiptReading Parse(params string[] lines)
        => ReceiptParser.Parse(lines.Select(t => new OcrLine(t, 0.9)).ToArray());

    [Fact]
    public void Station_is_the_brand_not_the_fuel_type_line()
    {
        var r = Parse("IndianOil", "Indane Service Station", "Fuel :E20 PETROL", "Total Amount: 1005.00");
        Assert.Equal("IndianOil", r.StationName);
        Assert.NotEqual("Fuel :E20 PETROL", r.StationName);
    }

    [Fact]
    public void Station_fallback_skips_field_label_lines()
    {
        // No brand keyword present: the fallback must skip the fuel-type / amount field lines and pick the outlet name.
        var r = Parse("Fuel :E20 PETROL", "Total: 500.00", "Krishna Fuels Pvt Ltd");
        Assert.Equal("Krishna Fuels Pvt Ltd", r.StationName);
    }

    [Fact]
    public void Bill_number_is_read_from_a_labelled_line()
    {
        var r = Parse("IndianOil", "Bill No : 916021", "Total Amount: 1005.00");
        Assert.Equal("916021", r.BillNumber?.Value);
    }

    [Fact]
    public void Total_amount_is_read()
    {
        var r = Parse("IndianOil", "Fuel :E20 PETROL", "Total Amount: 1005.00");
        Assert.Equal("1005.00", r.Amount?.Value);
    }
}

/// <summary>Low-confidence OCR must be shown as a hint but not auto-accepted (MinimumOCRConfidence contract).</summary>
public class OcrPrefillTests
{
    [Theory]
    [InlineData(0.34, 0.70, false)] // the DL10CK2977 odometer: 0.34 < 0.70 -> do not prefill
    [InlineData(0.95, 0.70, true)]  // confident -> prefill
    [InlineData(0.70, 0.70, true)]  // at threshold -> prefill
    [InlineData(null, 0.70, true)]  // unknown confidence -> keep old behaviour (prefill)
    [InlineData(0.34, 0.0, true)]   // threshold disabled -> prefill
    public void ShouldPrefill_respects_minimum_confidence(double? confidence, double min, bool expected)
        => Assert.Equal(expected, Orient.Mobile.Core.OcrValueBuilder.ShouldPrefill(confidence, min));
}

/// <summary>Regression for HR51CN1535: a mis-read "Rate (/L)" label must not pre-fill an impossible rate like ₹2/L.</summary>
public class PumpDisplayParserTests
{
    [Fact]
    public void Implausible_label_rate_is_not_prefilled()
    {
        var lines = new[] { new OcrLine("Rate (/L)", 0.9), new OcrLine("2.00", 0.9) };
        var r = PumpDisplayParser.Parse(lines, 1m, Orient.Domain.FuelType.Petrol);
        Assert.Null(r.Rate); // ₹2 is below any real fuel price (50-250)
    }

    [Fact]
    public void Plausible_label_rate_is_taken()
    {
        var lines = new[] { new OcrLine("Rate (/L)", 0.9), new OcrLine("101.72", 0.9) };
        var r = PumpDisplayParser.Parse(lines, 1m, Orient.Domain.FuelType.Petrol);
        Assert.Equal("101.72", r.Rate?.Value);
    }

    /// <summary>Regression: a CNG pump prices by weight ("Rupees", "kg", "Rs/kg") — all three fields must be read.</summary>
    [Fact]
    public void Cng_pump_rupees_per_kg_is_read()
    {
        var lines = new[]
        {
            new OcrLine("394.19 Rupees", 0.9),
            new OcrLine("4.532 kg", 0.9),
            new OcrLine("86.78 Rs/kg", 0.9),
        };
        var r = PumpDisplayParser.Parse(lines, 2m, Orient.Domain.FuelType.CNG);
        Assert.Equal("86.78", r.Rate?.Value);
        Assert.Equal("4.532", r.Quantity?.Value);
        Assert.Equal("394.19", r.Amount?.Value);
    }
}

/// <summary>Regression: a correct low-confidence read is pre-filled, so an empty field must NOT demand a "reason".</summary>
public class OcrReasonTests
{
    [Fact]
    public void Empty_value_never_needs_a_reason()
        => Assert.False(Orient.Mobile.Core.OcrValueBuilder.NeedsReason("DL10CK2977", "", null, requireReason: true));

    [Fact]
    public void Unchanged_value_needs_no_reason()
        => Assert.False(Orient.Mobile.Core.OcrValueBuilder.NeedsReason("DL10CK2977", "DL10CK2977", null, requireReason: true));

    [Fact]
    public void Changed_value_without_reason_needs_a_reason()
        => Assert.True(Orient.Mobile.Core.OcrValueBuilder.NeedsReason("DL10CK2977", "DL10CK2988", null, requireReason: true));

    [Fact]
    public void Changed_value_with_reason_is_satisfied()
        => Assert.False(Orient.Mobile.Core.OcrValueBuilder.NeedsReason("DL10CK2977", "DL10CK2988", "misread last digit", requireReason: true));
}
