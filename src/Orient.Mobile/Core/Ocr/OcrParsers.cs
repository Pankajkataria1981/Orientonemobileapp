using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Orient.Domain;

namespace Orient.Mobile.Core.Ocr;

/// <summary>A recognised line of text with the recogniser's confidence (0..1, null when not provided). Top/Left are the
/// line's pixel position in the source image when the recogniser supplies a bounding box (null for server reads and
/// callers that pass plain text) — used to order the lines of a stacked (two/three-line) number plate.</summary>
public sealed record OcrLine(string Text, double? Confidence, double? Top = null, double? Left = null);

/// <summary>A parsed candidate value. DetectedText is the raw text it came from.</summary>
public sealed record OcrCandidate(string Value, string DetectedText, double? Confidence);

// ------------------------------------------------------------------------------------------------
// Number plate
// ------------------------------------------------------------------------------------------------

public sealed record PlateParseResult(OcrCandidate? Best, IReadOnlyList<OcrCandidate> All, int? MatchedVehicleId, bool FormatValid);

public static class PlateParser
{
    private static readonly Dictionary<char, char> ToDigit = new() { ['O'] = '0', ['Q'] = '0', ['D'] = '0', ['I'] = '1', ['L'] = '1', ['Z'] = '2', ['S'] = '5', ['B'] = '8', ['G'] = '6', ['T'] = '7' };
    private static readonly Dictionary<char, char> ToLetter = new() { ['0'] = 'O', ['1'] = 'I', ['2'] = 'Z', ['5'] = 'S', ['8'] = 'B', ['6'] = 'G', ['7'] = 'T' };
    private static readonly Regex Shape = new(@"^([A-Z0-9]{2})([A-Z0-9]{1,2})([A-Z0-9]{0,3}?)([A-Z0-9]{1,4})$", RegexOptions.Compiled);

    /// <param name="knownVehicles">Normalised registration → vehicle id (vehicles assigned to this driver).</param>
    /// <param name="fleetPlates">Normalised registrations of every active company vehicle — used to correct an OCR
    /// read toward a real plate even when the vehicle is not assigned to this driver (no id, still flagged for review).</param>
    public static PlateParseResult Parse(IReadOnlyList<OcrLine> lines, IReadOnlyDictionary<string, int>? knownVehicles = null,
        IReadOnlySet<string>? fleetPlates = null)
    {
        var candidates = new List<OcrCandidate>();
        // Order the lines top-to-bottom, then left-to-right, so a stacked plate (two lines on trucks/vans, sometimes a
        // separate "IND" row) reads in the right sequence even when the recogniser returns its blocks out of order —
        // otherwise "DL1LA"/"F2607" could join as "F2607 DL1LA". Position is null for a single server line: order is kept.
        var ordered = lines
            .Select((l, i) => (l, i))
            .OrderBy(x => x.l.Top ?? x.i)
            .ThenBy(x => x.l.Left ?? 0)
            .Select(x => x.l)
            .ToList();

        var texts = new List<(string text, double? conf)>();
        for (var i = 0; i < ordered.Count; i++)
        {
            texts.Add((ordered[i].Text, ordered[i].Confidence));
            if (i + 1 < ordered.Count) // two-line plates ("DL 3C" / "AB 1234")
                texts.Add((ordered[i].Text + " " + ordered[i + 1].Text, Min(ordered[i].Confidence, ordered[i + 1].Confidence)));
        }
        // A plate split across three lines (e.g. an "IND" row above the two plate lines) that no adjacent pair captures:
        // try the whole set joined in reading order too ("IND" is stripped during normalization below).
        if (ordered.Count > 2)
            texts.Add((string.Join(" ", ordered.Select(o => o.Text)), ordered.Min(o => o.Confidence ?? 0)));

        foreach (var (text, conf) in texts)
        {
            var norm = VehicleNumber.Normalize(text.Replace("IND", "", StringComparison.OrdinalIgnoreCase));
            if (norm.Length is < 6 or > 11) continue;
            foreach (var fixedValue in Corrections(norm))
            {
                if (VehicleNumber.LooksValid(fixedValue) && candidates.All(c => c.Value != fixedValue))
                    candidates.Add(new OcrCandidate(fixedValue, text, fixedValue == norm ? conf : conf * 0.9));
            }
        }

        int? matched = null;
        OcrCandidate? best = null;
        if (knownVehicles is { Count: > 0 })
        {
            foreach (var c in candidates)
                if (knownVehicles.TryGetValue(c.Value, out var id)) { best = c; matched = id; break; }
            if (best == null)
            {
                // Tolerate a single-character OCR error against the cached list.
                foreach (var c in candidates)
                {
                    var hit = knownVehicles.Keys.FirstOrDefault(k => EditDistance(k, c.Value) <= 1);
                    if (hit != null) { best = new OcrCandidate(hit, c.DetectedText, c.Confidence * 0.8); matched = knownVehicles[hit]; break; }
                }
            }
        }
        // Not one of the driver's assigned vehicles: correct the read toward the wider company fleet master so the
        // characters are right (the "not assigned — flagged for review" notice still applies, since there is no id).
        if (best == null && fleetPlates is { Count: > 0 })
        {
            foreach (var c in candidates)
                if (fleetPlates.Contains(c.Value)) { best = c; break; }
            if (best == null)
            {
                foreach (var c in candidates)
                {
                    // Snap only when exactly one fleet plate is within a single-character edit — never on an ambiguous guess.
                    var near = fleetPlates.Where(k => EditDistance(k, c.Value) <= 1).Take(2).ToList();
                    if (near.Count == 1) { best = new OcrCandidate(near[0], c.DetectedText, (c.Confidence ?? 0.5) * 0.8); break; }
                }
            }
        }
        best ??= candidates.OrderByDescending(c => c.Confidence ?? 0).ThenByDescending(c => c.Value.Length).FirstOrDefault();
        return new PlateParseResult(best, candidates, matched, best != null && VehicleNumber.LooksValid(best.Value));
    }

    /// <summary>Validates a typed/edited plate against format and the cached list.</summary>
    public static (string Normalized, bool FormatValid, int? VehicleId) Validate(string? input, IReadOnlyDictionary<string, int>? knownVehicles)
    {
        var n = VehicleNumber.Normalize(input);
        int? id = knownVehicles != null && knownVehicles.TryGetValue(n, out var v) ? v : null;
        return (n, VehicleNumber.LooksValid(n), id);
    }

    /// <summary>Position-aware letter/digit confusions: state code letters, district digits, series letters, number digits.</summary>
    internal static IEnumerable<string> Corrections(string norm)
    {
        yield return norm;
        // BH series: 22BH1234AA
        if (norm.Length >= 9 && norm.Substring(2, 2) is "BH" or "8H")
        {
            var sbh = new StringBuilder();
            for (var i = 0; i < norm.Length; i++)
            {
                var ch = norm[i];
                if (i < 2 || (i >= 4 && i < 8)) sbh.Append(ToDigit.GetValueOrDefault(ch, ch));
                else if (i is 2 or 3) sbh.Append(i == 2 ? 'B' : 'H');
                else sbh.Append(ToLetter.GetValueOrDefault(ch, ch));
            }
            yield return sbh.ToString();
        }
        var m = Shape.Match(norm);
        if (!m.Success) yield break;
        // Try district lengths 1..2 and series lengths 0..3 so that total length fits.
        for (var districtLen = 2; districtLen >= 1; districtLen--)
        {
            for (var seriesLen = 3; seriesLen >= 0; seriesLen--)
            {
                var numberLen = norm.Length - 2 - districtLen - seriesLen;
                if (numberLen is < 1 or > 4) continue;
                var sb = new StringBuilder(norm.Length);
                for (var i = 0; i < norm.Length; i++)
                {
                    var ch = norm[i];
                    bool wantLetter = i < 2 || (i >= 2 + districtLen && i < 2 + districtLen + seriesLen);
                    sb.Append(wantLetter ? ToLetter.GetValueOrDefault(ch, ch) : ToDigit.GetValueOrDefault(ch, ch));
                }
                yield return sb.ToString();
            }
        }
    }

    internal static int EditDistance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }

    private static double? Min(double? a, double? b) => a.HasValue && b.HasValue ? Math.Min(a.Value, b.Value) : a ?? b;
}

// ------------------------------------------------------------------------------------------------
// Odometer
// ------------------------------------------------------------------------------------------------

public enum OdometerWarning { None, Rollback, LargeJump, NoReference }

public sealed record OdometerCheck(OdometerWarning Warning, long? DistanceKm);

public static class OdometerParser
{
    private static readonly Regex DigitRun = new(@"\d[\d\s,\.]*\d|\d", RegexOptions.Compiled);

    /// <summary>
    /// Extracts candidate odometer readings (whole km, digits only). A trailing single tenth digit separated by a
    /// DECIMAL POINT (e.g. "45210.7") is dropped. A space is treated as digit grouping, NOT a decimal separator:
    /// OCR often splits the last digit of an odometer ("146727" → "14672 7"), and treating that space as a decimal
    /// used to drop the real units digit. Longest plausible number (3..7 digits) wins.
    /// </summary>
    public static IReadOnlyList<OcrCandidate> Parse(IReadOnlyList<OcrLine> lines)
    {
        var result = new List<OcrCandidate>();
        foreach (var line in lines)
        {
            var upper = line.Text.ToUpperInvariant();
            // Ignore trip meters and clock-looking values.
            if (upper.Contains("TRIP") || Regex.IsMatch(upper, @"\d{1,2}:\d{2}")) continue;
            // Letter/digit confusions are fixed only next to digits (so words like "ODO", "KM" stay intact).
            var text = Regex.Replace(upper, @"(?<=\d)[ODILSBZ]|[ODILSBZ](?=\d)", m => m.Value switch
            {
                "O" or "D" => "0", "I" or "L" => "1", "S" => "5", "B" => "8", "Z" => "2", _ => m.Value
            });
            foreach (Match m in DigitRun.Matches(text))
            {
                var raw = m.Value;
                // Only a decimal point marks tenths; a space is OCR grouping and must be kept as part of the number.
                var tenths = Regex.Match(raw, @"^(.*\d)\.(\d)$");
                if (tenths.Success) raw = tenths.Groups[1].Value;
                var digits = new string(raw.Where(char.IsDigit).ToArray()).TrimStart('0');
                if (digits.Length is < 3 or > 7) continue;
                if (result.All(c => c.Value != digits))
                    result.Add(new OcrCandidate(digits, line.Text, line.Confidence));
            }
        }
        return result.OrderByDescending(c => c.Value.Length).ThenByDescending(c => c.Confidence ?? 0).ToList();
    }

    public static string DigitsOnly(string? input) => new((input ?? "").Where(char.IsDigit).ToArray());

    /// <summary>Compares with the last known odometer. Rollback = lower than last; LargeJump = more than maxKm since last.</summary>
    public static OdometerCheck Check(long reading, long? lastKnownKm, int maxReasonableKm)
    {
        if (lastKnownKm is null) return new OdometerCheck(OdometerWarning.NoReference, null);
        var distance = reading - lastKnownKm.Value;
        if (distance < 0) return new OdometerCheck(OdometerWarning.Rollback, distance);
        if (maxReasonableKm > 0 && distance > maxReasonableKm) return new OdometerCheck(OdometerWarning.LargeJump, distance);
        return new OdometerCheck(OdometerWarning.None, distance);
    }
}

// ------------------------------------------------------------------------------------------------
// Pump display: rate / quantity / amount
// ------------------------------------------------------------------------------------------------

public sealed record PumpReading(OcrCandidate? Rate, OcrCandidate? Quantity, OcrCandidate? Amount, bool Consistent, decimal? Difference);

public static class PumpDisplayParser
{
    private static readonly Regex Number = new(@"\d{1,6}(?:[\.,]\d{1,3})?", RegexOptions.Compiled);

    /// <param name="tolerance">FuelCalculationTolerance setting (INR).</param>
    public static PumpReading Parse(IReadOnlyList<OcrLine> lines, decimal tolerance, FuelType fuelType)
    {
        OcrCandidate? rate = null, qty = null, amount = null;
        var unlabeled = new List<(decimal value, OcrCandidate cand)>();

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var upper = line.Text.ToUpperInvariant();
            var nums = Number.Matches(Clean(line.Text)).Select(m => m.Value.Replace(',', '.')).ToList();
            // Labels are often on their own line with the value on the next line.
            if (nums.Count == 0 && i + 1 < lines.Count)
            {
                var next = Number.Matches(Clean(lines[i + 1].Text)).Select(m => m.Value.Replace(',', '.')).FirstOrDefault();
                if (next != null) nums.Add(next);
            }
            var first = nums.FirstOrDefault();
            if (first == null) continue;
            var cand = new OcrCandidate(first, line.Text, line.Confidence);
            // Only accept a label-matched rate if it is a plausible fuel price. Otherwise a mis-read label line (e.g.
            // "Rate (/L)" with a stray "2" next to it) would pre-fill an impossible rate like ₹2/L.
            // CNG pumps price by weight: labels read "Rs/kg", "₹/kg" or "per kg" and the quantity is in kilograms.
            if (rate == null && Regex.IsMatch(upper, @"RATE|PRICE|/\s*L|PER\s*L|/\s*KG|PER\s*KG|RS\s*/|₹\s*/") && IsPlausibleRate(first, fuelType)) rate = cand;
            else if (qty == null && Regex.IsMatch(upper, @"VOL|QTY|QUANT|LIT|LTR|\bL\b|KGS?")) qty = cand;
            else if (amount == null && Regex.IsMatch(upper, @"AMOUNT|AMT|SALE|TOTAL|RUPEES?|RS\.?|₹|INR")) amount = cand;
            foreach (var n in nums)
                if (decimal.TryParse(n, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) && v > 0)
                    unlabeled.Add((v, new OcrCandidate(n, line.Text, line.Confidence)));
        }

        // If labels did not give all three, search for the triple that satisfies rate * qty ≈ amount.
        if (rate == null || qty == null || amount == null)
        {
            var (minRate, maxRate) = PlausibleRate(fuelType);
            (OcrCandidate r, OcrCandidate q, OcrCandidate a, decimal diff)? bestTriple = null;
            foreach (var r in unlabeled.Where(x => x.value >= minRate && x.value <= maxRate))
                foreach (var q in unlabeled.Where(x => x.cand != r.cand && x.value > 0 && x.value <= 500))
                    foreach (var a in unlabeled.Where(x => x.cand != r.cand && x.cand != q.cand))
                    {
                        if (FuelMath.IsConsistent(r.value, q.value, a.value, tolerance, out var d) && (bestTriple == null || Math.Abs(d) < Math.Abs(bestTriple.Value.diff)))
                            bestTriple = (r.cand, q.cand, a.cand, d);
                    }
            if (bestTriple != null)
            {
                rate ??= bestTriple.Value.r;
                qty ??= bestTriple.Value.q;
                amount ??= bestTriple.Value.a;
            }
        }

        var consistent = false;
        decimal? difference = null;
        if (TryDec(rate, out var rv) && TryDec(qty, out var qv) && TryDec(amount, out var av))
        {
            consistent = FuelMath.IsConsistent(rv, qv, av, tolerance, out var d);
            difference = d;
        }
        return new PumpReading(rate, qty, amount, consistent, difference);
    }

    public static (decimal Min, decimal Max) PlausibleRate(FuelType type) => type == FuelType.CNG ? (40m, 200m) : (50m, 250m);

    private static bool IsPlausibleRate(string value, FuelType type)
    {
        var (min, max) = PlausibleRate(type);
        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) && v >= min && v <= max;
    }

    /// <summary>Fix O/o misread as zero only when adjacent to digits (never inside words like "VOLUME").</summary>
    private static string Clean(string s) => Regex.Replace(s, @"(?<=\d)[Oo]|[Oo](?=[\d\.,])", "0");

    private static bool TryDec(OcrCandidate? c, out decimal v)
    {
        v = 0;
        return c != null && decimal.TryParse(c.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out v);
    }
}

// ------------------------------------------------------------------------------------------------
// Receipt
// ------------------------------------------------------------------------------------------------

public sealed record ReceiptReading(OcrCandidate? BillNumber, DateTime? BillDate, string? BillDateText, OcrCandidate? Amount, string? StationName);

public static class ReceiptParser
{
    private static readonly Regex BillNo = new(@"(?:BILL|INVOICE|INV|RECEIPT|RCPT|TXN|TRANS(?:ACTION)?|MEMO|SL)\s*(?:NO|NUMBER|#|ID)?\s*[:\.\-#]?\s*([A-Z0-9][A-Z0-9\-/]{2,20})", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DateRx = new(@"\b(\d{1,2})[\-/\.](\d{1,2})[\-/\.](\d{2,4})\b|\b(\d{4})[\-/\.](\d{1,2})[\-/\.](\d{1,2})\b", RegexOptions.Compiled);
    private static readonly Regex AmountRx = new(@"(\d{1,6}[\.,]\d{2})|(\d{2,6})", RegexOptions.Compiled);
    // Brand / station-type words only. Deliberately NOT bare "FUEL"/"PETROL"/"CNG": those appear on a fuel-TYPE line
    // (e.g. "Fuel :E20 PETROL") and would be mistaken for the station name. No-space variants cover OCR that drops the
    // space ("IndianOil").
    private static readonly string[] StationWords = { "FILLING STATION", "SERVICE STATION", "PETROL PUMP", "INDIAN OIL", "INDIANOIL",
        "IOCL", "BPCL", "BHARAT PETROLEUM", "BHARATPETROLEUM", "HPCL", "HINDUSTAN PETROLEUM", "HINDUSTANPETROLEUM",
        "NAYARA", "JIO-BP", "JIOBP", "RELIANCE", "ESSAR", "SHELL", "IGL", "MGL" };
    // Lines that are receipt fields, never the station name (used to skip them in the station fallback).
    private static readonly Regex FieldLabelLine = new(@"^\s*(BILL|TRN|TXN|ATND|RECEIPT|VEHI|MOB|DATE|TIME|FP|NOZ|NOZL|FUEL|PRESET|RATE|SALE|VOL|AMOUNT|AMT|QTY|QUANT|NET|TOTAL|GST|TIN|PRICE)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static ReceiptReading Parse(IReadOnlyList<OcrLine> lines, DateTime? referenceLocalDate = null)
    {
        OcrCandidate? bill = null, amount = null;
        DateTime? date = null;
        string? dateText = null, station = null;
        decimal bestAmount = -1;

        foreach (var line in lines)
        {
            var upper = line.Text.ToUpperInvariant();
            if (bill == null)
            {
                var m = BillNo.Match(upper);
                if (m.Success && m.Groups[1].Value.Any(char.IsDigit))
                    bill = new OcrCandidate(m.Groups[1].Value.Trim(), line.Text, line.Confidence);
            }
            if (date == null)
            {
                var dm = DateRx.Match(upper);
                if (dm.Success && TryDate(dm, out var d) && (referenceLocalDate == null || Math.Abs((d - referenceLocalDate.Value.Date).TotalDays) <= 400))
                {
                    date = d;
                    dateText = dm.Value;
                }
            }
            if (station == null && StationWords.Any(w => upper.Contains(w)))
                station = line.Text.Trim();
            if (Regex.IsMatch(upper, @"TOTAL|AMOUNT|AMT|NET|PAYABLE|RS|₹|INR|SALE"))
            {
                foreach (Match am in AmountRx.Matches(upper))
                {
                    if (decimal.TryParse(am.Value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var v) && v > bestAmount && v < 1_000_000)
                    {
                        bestAmount = v;
                        amount = new OcrCandidate(v.ToString("0.00", CultureInfo.InvariantCulture), line.Text, line.Confidence);
                    }
                }
            }
        }
        // Fallback: the station is usually at the top of the bill — take the first substantial line that is not a field
        // label (so "Fuel :E20 PETROL", "Bill No:…", amounts etc. are never picked as the station).
        station ??= lines.Select(l => l.Text.Trim())
            .FirstOrDefault(t => t.Length >= 4 && t.Any(char.IsLetter) && !FieldLabelLine.IsMatch(t));
        return new ReceiptReading(bill, date, dateText, amount, station);
    }

    private static bool TryDate(Match m, out DateTime date)
    {
        date = default;
        int day, month, year;
        if (m.Groups[1].Success)
        {
            day = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            month = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            year = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        }
        else
        {
            year = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
            month = int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture);
            day = int.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture);
        }
        if (year < 100) year += 2000;
        if (month is < 1 or > 12 || day < 1 || year < 2000 || day > DateTime.DaysInMonth(year, month)) return false;
        date = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Unspecified);
        return true;
    }
}
