using System.Globalization;
using Orient.Application.Common;
using Orient.Application.Evidence;
using Orient.Application.Rules;
using Orient.Contracts;
using Orient.Contracts.Auth;
using Orient.Domain;

namespace Orient.Application.Validation;

/// <summary>Collects field errors; <see cref="ThrowIfAny"/> raises a 400 VALIDATION_FAILED.</summary>
public sealed class ValidationBuilder
{
    private readonly Dictionary<string, List<string>> _errors = new(StringComparer.Ordinal);

    public bool HasErrors => _errors.Count > 0;

    public ValidationBuilder Add(string field, string message)
    {
        if (!_errors.TryGetValue(field, out var list)) _errors[field] = list = new List<string>();
        list.Add(message);
        return this;
    }

    public void Require(bool condition, string field, string message)
    {
        if (!condition) Add(field, message);
    }

    public void MaxLength(string? value, int max, string field)
    {
        if (value is not null && value.Length > max) Add(field, $"Must be at most {max} characters.");
    }

    public void Required(string? value, int max, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) Add(field, "Is required.");
        else MaxLength(value, max, field);
    }

    public void NotEmpty(Guid value, string field)
    {
        if (value == Guid.Empty) Add(field, "Must be a non-empty GUID.");
    }

    public void Defined<TEnum>(TEnum value, string field) where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value)) Add(field, $"Value {Convert.ToInt64(value, CultureInfo.InvariantCulture)} is not a valid {typeof(TEnum).Name}.");
    }

    public IReadOnlyDictionary<string, string[]> ToDictionary() => _errors.ToDictionary(k => k.Key, v => v.Value.ToArray());

    public void ThrowIfAny()
    {
        if (HasErrors) throw OrientApiException.Validation(ToDictionary());
    }
}

/// <summary>Server-side validation of every request DTO (never trust the client). Pure: no I/O.</summary>
public static class RequestValidators
{
    /// <summary>Oldest device time accepted for an offline record (older data is rejected, not silently stored).</summary>
    public const int MaxPastDays = 120;
    /// <summary>Device time further in the future than this is absurd (clock-skew rule flags smaller deviations).</summary>
    public static readonly TimeSpan MaxFuture = TimeSpan.FromHours(24);
    public const int MaxGpsPointsPerBatch = 1000;
    public const int MaxSyncStatusItems = 500;

    public static void Time(ValidationBuilder v, DateTime value, DateTime nowUtc, string field)
    {
        if (value == default) { v.Add(field, "Is required."); return; }
        var utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value;
        if (utc > nowUtc + MaxFuture) v.Add(field, "Is too far in the future.");
        else if (utc < nowUtc.AddDays(-MaxPastDays)) v.Add(field, $"Is older than {MaxPastDays} days.");
    }

    public static void Fix(ValidationBuilder v, GeoFix? fix, DateTime nowUtc, string field)
    {
        if (fix is null) return; // "no fix" is legitimate (flagged by rules), coordinates are never invented
        if (double.IsNaN(fix.Latitude) || double.IsNaN(fix.Longitude) || !GeoMath.IsValidCoordinate(fix.Latitude, fix.Longitude))
            v.Add(field + ".latitude", "Latitude/longitude are out of range or (0,0).");
        if (fix.AccuracyMeters is { } a && (double.IsNaN(a) || a < 0 || a > 100_000)) v.Add(field + ".accuracyMeters", "Must be between 0 and 100000.");
        if (fix.AltitudeMeters is { } alt && (double.IsNaN(alt) || alt < -1_000 || alt > 100_000)) v.Add(field + ".altitudeMeters", "Out of range.");
        if (fix.SpeedMps is { } s && (double.IsNaN(s) || s < 0 || s > 350)) v.Add(field + ".speedMps", "Must be between 0 and 350 m/s.");
        if (fix.HeadingDegrees is { } h && (double.IsNaN(h) || h < 0 || h > 360)) v.Add(field + ".headingDegrees", "Must be between 0 and 360.");
        if (fix.FixTimeUtc != default) Time(v, fix.FixTimeUtc, nowUtc, field + ".fixTimeUtc");
        else v.Add(field + ".fixTimeUtc", "Is required when a location is supplied.");
        v.MaxLength(fix.Provider, 20, field + ".provider");
    }

    public static void Signals(ValidationBuilder v, DeviceSignals? s, string field)
    {
        if (s is null) { v.Add(field, "Is required."); return; }
        if (s.BatteryPercent is { } b && (b < 0 || b > 100)) v.Add(field + ".batteryPercent", "Must be between 0 and 100.");
        v.MaxLength(s.NetworkType, 30, field + ".networkType");
    }

    public static void Evidence(ValidationBuilder v, IReadOnlyList<EvidenceRef>? evidence, OwnerType owner, DateTime nowUtc, long maxBytes, string field = "evidence")
    {
        if (evidence is null) { v.Add(field, "Must be an array (may be empty)."); return; }
        if (evidence.Count > EvidencePolicy.MaxEvidencePerTransaction) v.Add(field, $"At most {EvidencePolicy.MaxEvidencePerTransaction} evidence items.");
        var seen = new HashSet<Guid>();
        for (var i = 0; i < evidence.Count; i++)
        {
            var e = evidence[i];
            var f = $"{field}[{i}]";
            if (e is null) { v.Add(f, "Is required."); continue; }
            v.NotEmpty(e.EvidenceId, f + ".evidenceId");
            if (!seen.Add(e.EvidenceId)) v.Add(f + ".evidenceId", "Duplicate evidence id in this transaction.");
            v.Defined(e.Kind, f + ".kind");
            if (Enum.IsDefined(e.Kind) && !EvidencePolicy.IsAllowedFor(owner, e.Kind)) v.Add(f + ".kind", $"Evidence kind {e.Kind} is not allowed for {owner}.");
            if (!EvidencePolicy.IsSha256Hex(EvidencePolicy.NormalizeSha256(e.Sha256))) v.Add(f + ".sha256", "Must be a 64-character hex SHA-256.");
            if (e.SizeBytes <= 0 || e.SizeBytes > maxBytes) v.Add(f + ".sizeBytes", $"Must be between 1 and {maxBytes} bytes.");
            v.Required(e.ContentType, 100, f + ".contentType");
            Time(v, e.CapturedUtc, nowUtc, f + ".capturedUtc");
            if (e.SharpnessScore is { } sh && (sh < 0 || sh > 1)) v.Add(f + ".sharpnessScore", "Must be between 0 and 1.");
            if (e.BrightnessScore is { } br && (br < 0 || br > 1)) v.Add(f + ".brightnessScore", "Must be between 0 and 1.");
            if (e.FacesDetected is { } fc && (fc < 0 || fc > 50)) v.Add(f + ".facesDetected", "Must be between 0 and 50.");
        }
    }

    // ------------------------------------------------------------------ Auth
    public static void Validate(LoginRequest? r)
    {
        var v = new ValidationBuilder();
        if (r is null) { v.Add("body", "Is required."); v.ThrowIfAny(); return; }
        v.Required(r.EmployeeCode, 30, "employeeCode");
        if (string.IsNullOrEmpty(r.Password)) v.Add("password", "Is required.");
        else v.MaxLength(r.Password, 256, "password");
        Device(v, r.Device, "device");
        v.ThrowIfAny();
    }

    public static void Device(ValidationBuilder v, DeviceInfo? d, string field)
    {
        if (d is null) { v.Add(field, "Is required."); return; }
        v.NotEmpty(d.DeviceId, field + ".deviceId");
        v.Required(d.Platform, 20, field + ".platform");
        v.MaxLength(d.Manufacturer, 100, field + ".manufacturer");
        v.MaxLength(d.Model, 100, field + ".model");
        v.MaxLength(d.OsVersion, 50, field + ".osVersion");
        v.MaxLength(d.AppVersion, 30, field + ".appVersion");
        v.MaxLength(d.HardwareId, 100, field + ".hardwareId");
        v.MaxLength(d.PushToken, 500, field + ".pushToken");
        if (d.AppBuild < 0) v.Add(field + ".appBuild", "Must not be negative.");
    }

    public static void Validate(RefreshRequest? r)
    {
        var v = new ValidationBuilder();
        if (r is null) { v.Add("body", "Is required."); v.ThrowIfAny(); return; }
        v.Required(r.RefreshToken, 200, "refreshToken");
        v.ThrowIfAny();
    }

    public static void Validate(ForgotPasswordRequest? r)
    {
        var v = new ValidationBuilder();
        if (r is null) { v.Add("body", "Is required."); v.ThrowIfAny(); return; }
        v.Required(r.EmployeeCode, 30, "employeeCode");
        v.MaxLength(r.RegisteredMobile, 20, "registeredMobile");
        v.ThrowIfAny();
    }

    // ------------------------------------------------------------------ Attendance / duty
    public static void Validate(AttendanceSubmitRequest? r, DateTime nowUtc, long maxEvidenceBytes)
    {
        var v = new ValidationBuilder();
        if (r is null) { v.Add("body", "Is required."); v.ThrowIfAny(); return; }
        v.NotEmpty(r.AttendanceId, "attendanceId");
        v.Defined(r.AttendanceType, "attendanceType");
        v.Defined(r.Category, "category");
        if (r.ReportingLocationId is <= 0) v.Add("reportingLocationId", "Must be positive.");
        Time(v, r.DeviceCaptureTimeUtc, nowUtc, "deviceCaptureTimeUtc");
        Fix(v, r.Location, nowUtc, "location");
        Signals(v, r.Signals, "signals");
        v.MaxLength(r.Remarks, 1000, "remarks");
        if (r.SettingsVersion < 0) v.Add("settingsVersion", "Must not be negative.");
        Evidence(v, r.Evidence, OwnerType.Attendance, nowUtc, maxEvidenceBytes);
        v.ThrowIfAny();
    }

    public static readonly string[] DutyEndReasons = { "Employee", "DutyWindowExpired", "Logout", "ServerForced" };

    public static void Validate(DutyStartRequest? r, DateTime nowUtc, long maxEvidenceBytes)
    {
        var v = new ValidationBuilder();
        if (r is null) { v.Add("body", "Is required."); v.ThrowIfAny(); return; }
        v.NotEmpty(r.DutySessionId, "dutySessionId");
        Time(v, r.DeviceStartTimeUtc, nowUtc, "deviceStartTimeUtc");
        Fix(v, r.Location, nowUtc, "location");
        Signals(v, r.Signals, "signals");
        if (r.TrackingIntervalSeconds is < 5 or > 86400) v.Add("trackingIntervalSeconds", "Must be between 5 and 86400.");
        if (r.SettingsVersion < 0) v.Add("settingsVersion", "Must not be negative.");
        Evidence(v, r.Evidence ?? Array.Empty<EvidenceRef>(), OwnerType.DutySession, nowUtc, maxEvidenceBytes);
        v.ThrowIfAny();
    }

    public static void Validate(DutyEndRequest? r, DateTime nowUtc)
    {
        var v = new ValidationBuilder();
        if (r is null) { v.Add("body", "Is required."); v.ThrowIfAny(); return; }
        v.NotEmpty(r.DutySessionId, "dutySessionId");
        Time(v, r.DeviceEndTimeUtc, nowUtc, "deviceEndTimeUtc");
        Fix(v, r.Location, nowUtc, "location");
        if (!DutyEndReasons.Contains(r.EndReason, StringComparer.Ordinal)) v.Add("endReason", "Must be Employee, DutyWindowExpired, Logout or ServerForced.");
        v.ThrowIfAny();
    }

    // ------------------------------------------------------------------ GPS
    public static void Validate(GpsBatchRequest? r)
    {
        var v = new ValidationBuilder();
        if (r is null) { v.Add("body", "Is required."); v.ThrowIfAny(); return; }
        v.NotEmpty(r.BatchId, "batchId");
        if (r.Points is null || r.Points.Count == 0) v.Add("points", "At least one point is required.");
        else if (r.Points.Count > MaxGpsPointsPerBatch) v.Add("points", $"At most {MaxGpsPointsPerBatch} points per batch.");
        else
            for (var i = 0; i < r.Points.Count; i++)
            {
                var p = r.Points[i];
                if (p is null) { v.Add($"points[{i}]", "Is required."); continue; }
                if (p.GpsEventId == Guid.Empty) v.Add($"points[{i}].gpsEventId", "Must be a non-empty GUID.");
                if (p.DeviceCaptureTimeUtc == default) v.Add($"points[{i}].deviceCaptureTimeUtc", "Is required.");
                if (p.Provider is { Length: > 20 }) v.Add($"points[{i}].provider", "Must be at most 20 characters.");
            }
        v.ThrowIfAny();
    }

    /// <summary>
    /// Point-level plausibility checks performed by the API before the stored procedure (which performs its own
    /// coordinate/event checks). Returns a reject reason or null.
    /// </summary>
    public static string? GpsPointRejectReason(GpsPointDto p, DateTime nowUtc)
    {
        if (!Enum.IsDefined(p.EventType)) return "INVALID_EVENT_TYPE";
        if (p.DeviceCaptureTimeUtc > nowUtc + MaxFuture) return "CAPTURE_TIME_IN_FUTURE";
        if (p.DeviceCaptureTimeUtc < nowUtc.AddDays(-MaxPastDays)) return "CAPTURE_TIME_TOO_OLD";
        if (p.Latitude is { } lat && (double.IsNaN(lat) || double.IsInfinity(lat))) return "COORDINATES_OUT_OF_RANGE";
        if (p.Longitude is { } lon && (double.IsNaN(lon) || double.IsInfinity(lon))) return "COORDINATES_OUT_OF_RANGE";
        if (p.Latitude is { } la && p.Longitude is { } lo && la == 0 && lo == 0) return "COORDINATES_OUT_OF_RANGE";
        if (p.AccuracyMeters is { } a && (double.IsNaN(a) || double.IsInfinity(a))) return "INVALID_ACCURACY";
        return null;
    }

    // ------------------------------------------------------------------ Visits
    public static void Validate(VisitCreateRequest? r, DateTime nowUtc)
    {
        var v = new ValidationBuilder();
        if (r is null) { v.Add("body", "Is required."); v.ThrowIfAny(); return; }
        v.NotEmpty(r.VisitId, "visitId");
        if (r.AssignmentId == Guid.Empty) v.Add("assignmentId", "Must be null or a non-empty GUID.");
        if (r.VisitTypeId <= 0) v.Add("visitTypeId", "Is required.");
        if (r.VisitPurposeId is <= 0) v.Add("visitPurposeId", "Must be positive.");
        v.Required(r.PartyName, 200, "partyName");
        v.MaxLength(r.ContactPerson, 150, "contactPerson");
        v.MaxLength(r.ContactPhone, 20, "contactPhone");
        v.MaxLength(r.Purpose, 500, "purpose");
        v.MaxLength(r.PlannedLocationText, 500, "plannedLocationText");
        v.MaxLength(r.Remarks, 1000, "remarks");
        Coordinates(v, r.PlannedLatitude, r.PlannedLongitude, "plannedLatitude");
        Time(v, r.DeviceCreatedUtc, nowUtc, "deviceCreatedUtc");
        v.ThrowIfAny();
    }

    private static void Coordinates(ValidationBuilder v, double? lat, double? lon, string field)
    {
        if (lat is null && lon is null) return;
        if (lat is null || lon is null || !GeoMath.IsValidCoordinate(lat.Value, lon.Value)) v.Add(field, "Latitude and longitude must both be supplied and valid.");
    }

    public static void Validate(VisitCheckInRequest? r, Guid routeVisitId, DateTime nowUtc, long maxEvidenceBytes)
    {
        var v = new ValidationBuilder();
        if (r is null) { v.Add("body", "Is required."); v.ThrowIfAny(); return; }
        if (r.VisitId != routeVisitId) v.Add("visitId", "Must match the visit id in the URL.");
        Time(v, r.DeviceCheckInUtc, nowUtc, "deviceCheckInUtc");
        Fix(v, r.Location, nowUtc, "location");
        v.MaxLength(r.ResolvedAddress, 500, "resolvedAddress");
        Signals(v, r.Signals, "signals");
        Evidence(v, r.Evidence, OwnerType.Visit, nowUtc, maxEvidenceBytes);
        v.ThrowIfAny();
    }

    public static void Validate(VisitActivityRequest? r, Guid routeVisitId, DateTime nowUtc, long maxEvidenceBytes)
    {
        var v = new ValidationBuilder();
        if (r is null) { v.Add("body", "Is required."); v.ThrowIfAny(); return; }
        v.NotEmpty(r.ActivityId, "activityId");
        if (r.VisitId != routeVisitId) v.Add("visitId", "Must match the visit id in the URL.");
        Time(v, r.DeviceCapturedUtc, nowUtc, "deviceCapturedUtc");
        v.MaxLength(r.Notes, 2000, "notes");
        v.MaxLength(r.WorkDetails, 2000, "workDetails");
        v.MaxLength(r.ContactDetails, 500, "contactDetails");
        if (r.Checklist is null) v.Add("checklist", "Must be an array (may be empty).");
        else
        {
            if (r.Checklist.Count > 100) v.Add("checklist", "At most 100 checklist items.");
            for (var i = 0; i < r.Checklist.Count; i++)
            {
                var c = r.Checklist[i];
                if (c is null) { v.Add($"checklist[{i}]", "Is required."); continue; }
                v.Required(c.Item, 200, $"checklist[{i}].item");
                v.MaxLength(c.Remark, 500, $"checklist[{i}].remark");
            }
            if (r.Checklist.Where(c => c?.Item is not null).GroupBy(c => c.Item.Trim(), StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
                v.Add("checklist", "Checklist items must be unique.");
        }
        Evidence(v, r.Evidence, OwnerType.Visit, nowUtc, maxEvidenceBytes);
        v.ThrowIfAny();
    }

    public static void Validate(VisitCheckOutRequest? r, Guid routeVisitId, DateTime nowUtc, long maxEvidenceBytes)
    {
        var v = new ValidationBuilder();
        if (r is null) { v.Add("body", "Is required."); v.ThrowIfAny(); return; }
        if (r.VisitId != routeVisitId) v.Add("visitId", "Must match the visit id in the URL.");
        Time(v, r.DeviceCheckOutUtc, nowUtc, "deviceCheckOutUtc");
        Fix(v, r.Location, nowUtc, "location");
        v.Defined(r.Outcome, "outcome");
        v.MaxLength(r.WorkCompleted, 2000, "workCompleted");
        v.MaxLength(r.NextAction, 1000, "nextAction");
        v.MaxLength(r.Remarks, 1000, "remarks");
        if (r.FollowUpDateUtc is { } fu && (fu < nowUtc.AddDays(-MaxPastDays) || fu > nowUtc.AddYears(2))) v.Add("followUpDateUtc", "Out of range.");
        Evidence(v, r.Evidence, OwnerType.Visit, nowUtc, maxEvidenceBytes);
        v.ThrowIfAny();
    }

    public static TimeSpan? ParsePlannedTime(string? hhmm) =>
        string.IsNullOrWhiteSpace(hhmm) ? null
        : TimeSpan.TryParseExact(hhmm.Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out var t) ? t : TimeSpan.MinValue;

    public static void Validate(VisitPlanRequest? r, DateTime todayLocal)
    {
        var v = new ValidationBuilder();
        if (r is null) { v.Add("body", "Is required."); v.ThrowIfAny(); return; }
        v.NotEmpty(r.AssignmentId, "assignmentId");
        if (r.AssignedEmployeeId <= 0) v.Add("assignedEmployeeId", "Is required.");
        if (r.VisitTypeId <= 0) v.Add("visitTypeId", "Is required.");
        v.Required(r.PartyName, 200, "partyName");
        v.MaxLength(r.ContactPerson, 150, "contactPerson");
        v.MaxLength(r.ContactPhone, 20, "contactPhone");
        v.MaxLength(r.Purpose, 500, "purpose");
        v.MaxLength(r.LocationText, 500, "locationText");
        v.MaxLength(r.Instructions, 1000, "instructions");
        v.MaxLength(r.ExpectedOutcome, 500, "expectedOutcome");
        Coordinates(v, r.Latitude, r.Longitude, "latitude");
        if (r.PlannedDateLocal == default || r.PlannedDateLocal.Date < todayLocal.Date.AddDays(-1) || r.PlannedDateLocal.Date > todayLocal.Date.AddYears(1))
            v.Add("plannedDateLocal", "Must be a date from yesterday up to one year ahead.");
        if (ParsePlannedTime(r.PlannedTimeLocal) == TimeSpan.MinValue) v.Add("plannedTimeLocal", "Must be HH:mm.");
        v.Defined(r.Priority, "priority");
        v.ThrowIfAny();
    }

    public static void Validate(ReviewDecisionRequest? r)
    {
        var v = new ValidationBuilder();
        if (r is null) { v.Add("body", "Is required."); v.ThrowIfAny(); return; }
        if (r.Decision is not (VerificationStatus.Verified or VerificationStatus.Rejected or VerificationStatus.Flagged))
            v.Add("decision", "Must be Verified (2), Flagged (3) or Rejected (4).");
        if (string.IsNullOrWhiteSpace(r.Remarks) || r.Remarks.Trim().Length < 3) v.Add("remarks", "A remark of at least 3 characters is required.");
        v.MaxLength(r.Remarks, 1000, "remarks");
        v.ThrowIfAny();
    }

    // ------------------------------------------------------------------ Fuel
    public sealed record ParsedFuel(string VehicleNormalized, long OdometerKm, decimal Rate, decimal Quantity, decimal Amount, string? BillNumber, string? BillNormalized);

    public static string NormalizeBill(string? bill)
    {
        if (string.IsNullOrWhiteSpace(bill)) return "";
        return new string(bill.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
    }

    public static ParsedFuel Validate(FuelSubmitRequest? r, DateTime nowUtc, long maxEvidenceBytes, bool requireCorrectionReason)
    {
        var v = new ValidationBuilder();
        if (r is null) { v.Add("body", "Is required."); v.ThrowIfAny(); return null!; }
        v.NotEmpty(r.FuelTransactionId, "fuelTransactionId");
        if (r.VehicleId is <= 0) v.Add("vehicleId", "Must be positive.");
        v.Defined(r.FuelType, "fuelType");

        Ocr(v, r.VehicleNumber, "vehicleNumber", 30, requireCorrectionReason);
        Ocr(v, r.Odometer, "odometer", 50, requireCorrectionReason);
        Ocr(v, r.Rate, "rate", 50, requireCorrectionReason);
        Ocr(v, r.Quantity, "quantity", 50, requireCorrectionReason);
        Ocr(v, r.Amount, "amount", 50, requireCorrectionReason);
        if (r.BillNumber is not null) Ocr(v, r.BillNumber, "billNumber", 50, requireCorrectionReason, required: false);

        var vehicle = VehicleNumber.Normalize(r.VehicleNumber?.FinalValue);
        if (vehicle.Length is 0 or > 20) v.Add("vehicleNumber.finalValue", "Vehicle number is required (max 20 letters/digits).");

        long odometer = 0;
        if (!FuelFraudRules.TryParseDecimal(r.Odometer?.FinalValue, out var odo) || odo < 0 || odo > 9_999_999 || odo != decimal.Truncate(odo))
            v.Add("odometer.finalValue", "Must be a whole number of km between 0 and 9999999.");
        else odometer = (long)odo;
        if (!FuelFraudRules.TryParseDecimal(r.Rate?.FinalValue, out var rate) || rate <= 0 || rate > 9_999 || decimal.Round(rate, 2) != rate)
            v.Add("rate.finalValue", "Must be a positive amount with at most 2 decimals.");
        if (!FuelFraudRules.TryParseDecimal(r.Quantity?.FinalValue, out var qty) || qty <= 0 || qty > 9_999 || decimal.Round(qty, 3) != qty)
            v.Add("quantity.finalValue", "Must be a positive quantity with at most 3 decimals.");
        if (!FuelFraudRules.TryParseDecimal(r.Amount?.FinalValue, out var amount) || amount <= 0 || amount > 9_999_999 || decimal.Round(amount, 2) != amount)
            v.Add("amount.finalValue", "Must be a positive amount with at most 2 decimals.");

        var bill = string.IsNullOrWhiteSpace(r.BillNumber?.FinalValue) ? null : r.BillNumber!.FinalValue.Trim();
        var billNorm = NormalizeBill(bill);
        if (bill is not null && billNorm.Length == 0) v.Add("billNumber.finalValue", "Must contain letters or digits.");

        v.MaxLength(r.FuelStationName, 200, "fuelStationName");
        if (r.BillDateLocal is { } bd && (bd.Date > nowUtc.Date.AddDays(1) || bd.Date < nowUtc.Date.AddDays(-MaxPastDays))) v.Add("billDateLocal", "Out of range.");
        Time(v, r.DeviceCaptureTimeUtc, nowUtc, "deviceCaptureTimeUtc");
        Fix(v, r.Location, nowUtc, "location");
        Signals(v, r.Signals, "signals");
        if (r.SettingsVersion < 0) v.Add("settingsVersion", "Must not be negative.");
        Evidence(v, r.Evidence, OwnerType.Fuel, nowUtc, maxEvidenceBytes);
        v.ThrowIfAny();
        return new ParsedFuel(vehicle, odometer, rate, qty, amount, bill, billNorm.Length == 0 ? null : billNorm[..Math.Min(50, billNorm.Length)]);
    }

    public static (string? Bill, string? BillNormalized) Validate(FuelReceiptAttachRequest? r, Guid routeId, DateTime nowUtc, long maxEvidenceBytes, bool requireCorrectionReason)
    {
        var v = new ValidationBuilder();
        if (r is null) { v.Add("body", "Is required."); v.ThrowIfAny(); return default; }
        if (r.FuelTransactionId != routeId) v.Add("fuelTransactionId", "Must match the id in the URL.");
        if (r.BillNumber is not null) Ocr(v, r.BillNumber, "billNumber", 50, requireCorrectionReason, required: false);
        var bill = string.IsNullOrWhiteSpace(r.BillNumber?.FinalValue) ? null : r.BillNumber!.FinalValue.Trim();
        var billNorm = NormalizeBill(bill);
        if (bill is not null && billNorm.Length == 0) v.Add("billNumber.finalValue", "Must contain letters or digits.");
        v.MaxLength(r.FuelStationName, 200, "fuelStationName");
        if (r.BillDateLocal is { } bd && (bd.Date > nowUtc.Date.AddDays(1) || bd.Date < nowUtc.Date.AddDays(-MaxPastDays))) v.Add("billDateLocal", "Out of range.");
        Time(v, r.DeviceCaptureTimeUtc, nowUtc, "deviceCaptureTimeUtc");
        var ev = r.Evidence ?? Array.Empty<EvidenceRef>();
        Evidence(v, ev, OwnerType.Fuel, nowUtc, maxEvidenceBytes);
        if (ev.Count == 0) v.Add("evidence", "At least one receipt photo or PDF is required.");
        if (ev.Any(e => e is not null && e.Kind is not (EvidenceKind.FuelReceiptPhoto or EvidenceKind.FuelReceiptPdf)))
            v.Add("evidence", "Only FuelReceiptPhoto or FuelReceiptPdf may be attached.");
        v.ThrowIfAny();
        return (bill, billNorm.Length == 0 ? null : billNorm[..Math.Min(50, billNorm.Length)]);
    }

    private static void Ocr(ValidationBuilder v, OcrValue? o, string field, int maxFinal, bool requireReason, bool required = true)
    {
        if (o is null) { if (required) v.Add(field, "Is required."); return; }
        if (required) v.Required(o.FinalValue, maxFinal, field + ".finalValue"); else v.MaxLength(o.FinalValue, maxFinal, field + ".finalValue");
        v.MaxLength(o.DetectedText, 50, field + ".detectedText");
        if (o.Confidence is { } c && (double.IsNaN(c) || c < 0 || c > 1)) v.Add(field + ".confidence", "Must be between 0 and 1.");
        v.MaxLength(o.CorrectionReason, 500, field + ".correctionReason");
        v.Defined(o.Source, field + ".source");
        if (o.WasCorrected && requireReason && string.IsNullOrWhiteSpace(o.CorrectionReason)) v.Add(field + ".correctionReason", "A reason is required when an OCR value is corrected.");
    }

    // ------------------------------------------------------------------ Sync
    public static void Validate(DeviceHeartbeatRequest? r, DateTime nowUtc)
    {
        var v = new ValidationBuilder();
        if (r is null) { v.Add("body", "Is required."); v.ThrowIfAny(); return; }
        v.NotEmpty(r.DeviceId, "deviceId");
        if (r.DeviceTimeUtc == default) v.Add("deviceTimeUtc", "Is required.");
        if (r.PendingTransactions < 0 || r.PendingGpsPoints < 0 || r.PendingEvidence < 0 || r.LocalStorageBytes < 0) v.Add("pending", "Counts must not be negative.");
        v.MaxLength(r.LastSyncError, 1000, "lastSyncError");
        v.MaxLength(r.AppVersion, 30, "appVersion");
        Signals(v, r.Signals, "signals");
        v.ThrowIfAny();
    }
}
