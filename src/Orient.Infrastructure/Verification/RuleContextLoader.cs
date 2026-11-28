using System.Data;
using Dapper;
using Orient.Application.Abstractions;
using Orient.Application.Evidence;
using Orient.Application.Rules;
using Orient.Application.Validation;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Data;

namespace Orient.Infrastructure.Verification;

/// <summary>Server-computed fuel figures persisted on AppFuelTransaction.</summary>
public sealed record FuelComputed(
    int? VehicleId, Guid? PreviousTransactionId, long? PreviousOdometerKm, long? DistanceSinceLastKm, decimal? EfficiencyKmPerUnit,
    decimal ComputedAmount, decimal AmountDifference, int? FuelStationId, decimal? DistanceToStationMeters, double? HoursSinceLastRefill,
    Guid? DuplicateBillTransactionId);

/// <summary>
/// Builds the data-dependent contexts for the Application rule engines from SQL (same-day counts, previous refill, vehicle profile,
/// geofence target, duplicate bills, overlapping visits…). Used by the API at metadata receipt and by the verification worker,
/// so both evaluate exactly the same rules.
/// </summary>
public sealed class RuleContextLoader(ISettingsProvider settings, IClock clock)
{
    // ------------------------------------------------------------------ Attendance
    private sealed class TargetRow
    {
        public string LocationName { get; set; } = "";
        public decimal Latitude { get; set; }
        public decimal Longitude { get; set; }
        public int RadiusMeters { get; set; }
    }

    public async Task<AttendanceCheckContext> AttendanceAsync(IDbConnection cn, IDbTransaction? tx, int employeeId, AttendanceSubmitRequest r,
        DateTime serverReceivedUtc, ImageDuplicates dups, CancellationToken ct)
    {
        var target = await cn.QueryFirstOrDefaultAsync<TargetRow>(new CommandDefinition("""
            SELECT TOP (1) l.LocationName, l.Latitude, l.Longitude, l.RadiusMeters
            FROM dbo.AppReportingLocation AS l
            LEFT JOIN dbo.AppEmployeeLocation AS el ON el.ReportingLocationID = l.ReportingLocationID AND el.EmployeeID = @employeeId
            WHERE l.IsActive = 1
              AND ((@locId IS NOT NULL AND l.ReportingLocationID = @locId) OR (@locId IS NULL AND el.EmployeeID IS NOT NULL))
            ORDER BY CASE WHEN l.LocationType = @cat THEN 0 ELSE 1 END, el.IsPrimary DESC, l.ReportingLocationID
            """, new { employeeId, locId = r.ReportingLocationId, cat = (byte)r.Category }, tx, cancellationToken: ct));

        var dateLocal = clock.LocalDate(r.DeviceCaptureTimeUtc);
        var sameDay = await cn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM dbo.AppAttendance
            WHERE EmployeeID = @employeeId AND AttendanceDateLocal = @dateLocal AND AttendanceType = @type AND AttendanceID <> @id AND VerificationStatus <> 4
            """, new { employeeId, dateLocal, type = (byte)r.AttendanceType, id = r.AttendanceId }, tx, cancellationToken: ct));

        var selfie = r.Evidence.FirstOrDefault(e => e.Kind == EvidenceKind.AttendanceSelfie);
        var d = dups.For(selfie?.EvidenceId);
        return new AttendanceCheckContext
        {
            Request = r,
            ServerReceivedUtc = serverReceivedUtc,
            Target = target is null ? null : new GeofenceTarget(target.LocationName, (double)target.Latitude, (double)target.Longitude, target.RadiusMeters),
            MinAccuracyMeters = await settings.GetIntAsync(SettingKeys.MinimumGPSAccuracyMeters, 50, employeeId, ct),
            RequireSelfie = await settings.GetBoolAsync(SettingKeys.RequireAttendanceSelfie, true, employeeId, ct),
            RequireLiveness = await settings.GetBoolAsync(SettingKeys.EnableLivenessCheck, true, employeeId, ct),
            SameDaySameTypeCount = sameDay,
            SelfieExactDuplicates = d.Exact,
            SelfieNearDuplicates = d.Near
        };
    }

    // ------------------------------------------------------------------ Duty (no dedicated rule engine: common rules)
    public async Task<IReadOnlyList<RuleResult>> DutyAsync(int employeeId, GeoFix? fix, DeviceSignals signals, DateTime deviceStartUtc, bool offline,
        DateTime serverReceivedUtc, IReadOnlyList<EvidenceRef> evidence, ImageDuplicates dups, CancellationToken ct)
    {
        var minAcc = await settings.GetIntAsync(SettingKeys.MinimumGPSAccuracyMeters, 50, employeeId, ct);
        var results = new List<RuleResult>
        {
            CommonRules.Location(fix, minAcc),
            CommonRules.Mock(fix, signals),
            CommonRules.Device(signals),
            CommonRules.Clock(deviceStartUtc, fix, serverReceivedUtc, offline)
        };
        var selfie = evidence.FirstOrDefault(e => e.Kind == EvidenceKind.DutyStartSelfie);
        // RequireDutyStartSelfie (default false): a missing selfie is a flag, never a rejection of the duty start.
        var required = await settings.GetBoolAsync(SettingKeys.RequireDutyStartSelfie, false, employeeId, ct);
        var liveness = await settings.GetBoolAsync(SettingKeys.EnableLivenessCheck, true, employeeId, ct);
        if (selfie is not null || required) results.Add(CommonRules.Selfie(selfie, required, liveness));
        if (selfie is not null)
        {
            var d = dups.For(selfie.EvidenceId);
            results.Add(CommonRules.ImageReuse("Duty-start selfie", d.Exact, d.Near));
        }
        results.AddRange(VerificationWriter.ManualCaptureFlags(evidence));
        return results;
    }

    // ------------------------------------------------------------------ Visit
    private sealed class VisitRow
    {
        public Guid VisitID { get; set; }
        public int EmployeeID { get; set; }
        public Guid? AssignmentID { get; set; }
        public int? PartyID { get; set; }
        public string PartyName { get; set; } = "";
        public DateTime VisitDateLocal { get; set; }
        public decimal? PlannedLatitude { get; set; }
        public decimal? PlannedLongitude { get; set; }
        public decimal? AssignLat { get; set; }
        public decimal? AssignLon { get; set; }
        public decimal? PartyLat { get; set; }
        public decimal? PartyLon { get; set; }
        public DateTime? DeviceCheckInUtc { get; set; }
        public DateTime? ServerCheckInReceivedUtc { get; set; }
        public decimal? CheckInLatitude { get; set; }
        public decimal? CheckInLongitude { get; set; }
        public decimal? CheckInAccuracyMeters { get; set; }
        public decimal? CheckInAltitudeMeters { get; set; }
        public DateTime? CheckInFixTimeUtc { get; set; }
        public string? CheckInLocationProvider { get; set; }
        public bool? CheckInIsMockLocation { get; set; }
        public bool? CheckInCapturedOffline { get; set; }
        public DateTime? DeviceCheckOutUtc { get; set; }
        public decimal? CheckOutLatitude { get; set; }
        public decimal? CheckOutLongitude { get; set; }
        public decimal? CheckOutAccuracyMeters { get; set; }
        public DateTime? CheckOutFixTimeUtc { get; set; }
        public bool? CheckOutIsMockLocation { get; set; }
        public bool? MockLocationAppDetected { get; set; }
        public bool? DeveloperOptionsEnabled { get; set; }
        public bool? RootIndicators { get; set; }
        public bool? IsEmulator { get; set; }
        public bool? AutoTimeEnabled { get; set; }
    }

    public sealed record VisitEvaluation(VisitCheckContext Context, int EmployeeId, double? DistanceFromPlannedMeters, IReadOnlyList<RuleResult> Results);

    public async Task<VisitEvaluation?> VisitAsync(IDbConnection cn, IDbTransaction? tx, Guid visitId, DateTime serverNowUtc, ImageDuplicates dups,
        IReadOnlyList<EvidenceRow> evidence, CancellationToken ct)
    {
        var v = await cn.QuerySingleOrDefaultAsync<VisitRow>(new CommandDefinition("""
            SELECT v.VisitID, v.EmployeeID, v.AssignmentID, v.PartyID, v.PartyName, v.VisitDateLocal, v.PlannedLatitude, v.PlannedLongitude,
                   a.Latitude AS AssignLat, a.Longitude AS AssignLon, p.Latitude AS PartyLat, p.Longitude AS PartyLon,
                   v.DeviceCheckInUtc, v.ServerCheckInReceivedUtc, v.CheckInLatitude, v.CheckInLongitude, v.CheckInAccuracyMeters, v.CheckInAltitudeMeters,
                   v.CheckInFixTimeUtc, v.CheckInLocationProvider, v.CheckInIsMockLocation, v.CheckInCapturedOffline,
                   v.DeviceCheckOutUtc, v.CheckOutLatitude, v.CheckOutLongitude, v.CheckOutAccuracyMeters, v.CheckOutFixTimeUtc, v.CheckOutIsMockLocation,
                   v.MockLocationAppDetected, v.DeveloperOptionsEnabled, v.RootIndicators, v.IsEmulator, v.AutoTimeEnabled
            FROM dbo.AppVisitMaster AS v
            LEFT JOIN dbo.AppVisitAssignment AS a ON a.AssignmentID = v.AssignmentID
            LEFT JOIN dbo.AppPartyMaster AS p ON p.PartyID = ISNULL(v.PartyID, a.PartyID)
            WHERE v.VisitID = @visitId
            """, new { visitId }, tx, cancellationToken: ct));
        if (v is null) return null;
        var emp = v.EmployeeID;

        GeoFix? inFix = v.CheckInLatitude is null ? null : new GeoFix
        {
            Latitude = (double)v.CheckInLatitude, Longitude = (double)v.CheckInLongitude!.Value, AccuracyMeters = (double?)v.CheckInAccuracyMeters,
            AltitudeMeters = (double?)v.CheckInAltitudeMeters, FixTimeUtc = v.CheckInFixTimeUtc ?? v.DeviceCheckInUtc ?? serverNowUtc,
            Provider = v.CheckInLocationProvider, IsMock = v.CheckInIsMockLocation == true
        };
        GeoFix? outFix = v.CheckOutLatitude is null ? null : new GeoFix
        {
            Latitude = (double)v.CheckOutLatitude, Longitude = (double)v.CheckOutLongitude!.Value, AccuracyMeters = (double?)v.CheckOutAccuracyMeters,
            FixTimeUtc = v.CheckOutFixTimeUtc ?? v.DeviceCheckOutUtc ?? serverNowUtc, IsMock = v.CheckOutIsMockLocation == true
        };
        var expLat = v.PlannedLatitude ?? v.AssignLat ?? v.PartyLat;
        var expLon = v.PlannedLongitude ?? v.AssignLon ?? v.PartyLon;

        var overlapping = 0;
        if (v.DeviceCheckInUtc is { } ci)
            overlapping = await cn.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT COUNT(*) FROM dbo.AppVisitMaster
                WHERE EmployeeID = @emp AND VisitID <> @visitId AND DeviceCheckInUtc IS NOT NULL AND Status IN (2, 3)
                  AND DeviceCheckInUtc < @end AND ISNULL(DeviceCheckOutUtc, DATEADD(MINUTE, 1, DeviceCheckInUtc)) > @start
                """, new { emp, visitId, start = ci, end = v.DeviceCheckOutUtc ?? ci.AddMinutes(1) }, tx, cancellationToken: ct));

        var samePartySameDay = await cn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM dbo.AppVisitMaster
            WHERE EmployeeID = @emp AND VisitID <> @visitId AND VisitDateLocal = @date AND PartyName = @party AND Status NOT IN (5) AND VerificationStatus <> 4
            """, new { emp, visitId, date = v.VisitDateLocal, party = v.PartyName }, tx, cancellationToken: ct));

        double? historyDistance = null;
        if (inFix is not null && v.PartyID is not null)
        {
            var hist = (await cn.QueryAsync<(decimal Lat, decimal Lon)>(new CommandDefinition("""
                SELECT TOP (20) CheckInLatitude, CheckInLongitude FROM dbo.AppVisitMaster
                WHERE PartyID = @party AND VisitID <> @visitId AND CheckInLatitude IS NOT NULL AND VerificationStatus = 2
                ORDER BY DeviceCheckInUtc DESC
                """, new { party = v.PartyID, visitId }, tx, cancellationToken: ct))).ToList();
            if (hist.Count > 0) historyDistance = hist.Min(h => GeoMath.DistanceMeters(inFix.Latitude, inFix.Longitude, (double)h.Lat, (double)h.Lon));
        }

        var selfieRow = evidence.FirstOrDefault(e => e.EvidenceKind == EvidenceKind.VisitCheckInSelfie);
        var d = dups.For(selfieRow?.EvidenceID);
        var ctx = new VisitCheckContext
        {
            ServerReceivedUtc = v.ServerCheckInReceivedUtc ?? serverNowUtc,
            CheckInUtc = v.DeviceCheckInUtc, CheckOutUtc = v.DeviceCheckOutUtc, CheckInFix = inFix, CheckOutFix = outFix,
            Signals = new DeviceSignals
            {
                MockLocationAppDetected = v.MockLocationAppDetected == true, DeveloperOptionsEnabled = v.DeveloperOptionsEnabled == true,
                RootIndicators = v.RootIndicators == true, IsEmulator = v.IsEmulator == true, AutoTimeEnabled = v.AutoTimeEnabled != false
            },
            CapturedOffline = v.CheckInCapturedOffline == true,
            ExpectedLatitude = (double?)expLat, ExpectedLongitude = (double?)expLon,
            LocationToleranceMeters = await settings.GetIntAsync(SettingKeys.VisitLocationToleranceMeters, 300, emp, ct),
            MinAccuracyMeters = await settings.GetIntAsync(SettingKeys.MinimumGPSAccuracyMeters, 50, emp, ct),
            MinDurationMinutes = await settings.GetIntAsync(SettingKeys.VisitMinDurationMinutes, 5, emp, ct),
            MaxOpenHours = await settings.GetIntAsync(SettingKeys.VisitMaxOpenHours, 10, emp, ct),
            RequireSelfie = await settings.GetBoolAsync(SettingKeys.RequireVisitSelfie, true, emp, ct),
            RequireLiveness = await settings.GetBoolAsync(SettingKeys.EnableLivenessCheck, true, emp, ct),
            CheckInSelfie = selfieRow?.ToRef(),
            SelfieExactDuplicates = d.Exact, SelfieNearDuplicates = d.Near,
            OverlappingVisits = overlapping, SamePartySameDay = samePartySameDay, DistanceFromPartyHistoryMeters = historyDistance
        };
        double? plannedDistance = inFix is not null && expLat is not null && expLon is not null
            ? GeoMath.DistanceMeters(inFix.Latitude, inFix.Longitude, (double)expLat, (double)expLon) : null;

        var results = VisitRules.Evaluate(ctx).ToList();
        // Supporting / check-out photos are also checked for byte-identical reuse.
        var other = evidence.Where(e => e.EvidenceKind != EvidenceKind.VisitCheckInSelfie && EvidencePolicy.IsImageKind(e.EvidenceKind)).ToList();
        var otherExact = other.Sum(e => dups.For(e.EvidenceID).Exact);
        var otherNear = other.Sum(e => dups.For(e.EvidenceID).Near);
        if (otherExact > 0 || otherNear > 0) results.Add(CommonRules.ImageReuse("Visit", otherExact, otherNear));
        results.AddRange(VerificationWriter.ManualCaptureFlags(evidence.Select(e => e.ToRef())));
        return new VisitEvaluation(ctx, emp, plannedDistance, results);
    }

    // ------------------------------------------------------------------ Fuel
    private sealed class VehicleRow
    {
        public int VehicleID { get; set; }
        public string RegistrationNormalized { get; set; } = "";
        public byte FuelType { get; set; }
        public byte AllowedFuelTypes { get; set; }
        public decimal? TankCapacity { get; set; }
        public decimal? ExpectedEfficiency { get; set; }
        public bool IsActive { get; set; }
        public int Assigned { get; set; }
    }

    private sealed class PrevRow
    {
        public Guid FuelTransactionID { get; set; }
        public DateTime DeviceCaptureTimeUtc { get; set; }
        public long OdometerKm { get; set; }
        public decimal Quantity { get; set; }
    }

    private sealed class StationRow
    {
        public int FuelStationID { get; set; }
        public string StationName { get; set; } = "";
        public decimal Latitude { get; set; }
        public decimal Longitude { get; set; }
    }

    public sealed record ServerOcrValues(string? VehicleNumber, decimal? Odometer, decimal? Rate, decimal? Quantity, decimal? Amount);

    public async Task<(FuelCheckContext Context, FuelComputed Computed)> FuelAsync(IDbConnection cn, IDbTransaction? tx, int employeeId, Guid txId,
        FuelSubmitRequest r, RequestValidators.ParsedFuel p, DateTime serverReceivedUtc, ImageDuplicates dups, ServerOcrValues? ocr, CancellationToken ct)
    {
        var dateLocal = clock.LocalDate(r.DeviceCaptureTimeUtc);
        var vehicle = await cn.QueryFirstOrDefaultAsync<VehicleRow>(new CommandDefinition("""
            SELECT TOP (1) v.VehicleID, v.RegistrationNormalized, v.FuelType, v.AllowedFuelTypes, v.TankCapacity, v.ExpectedEfficiency, v.IsActive,
                   CASE WHEN EXISTS (SELECT 1 FROM dbo.AppVehicleAssignment AS a WHERE a.VehicleID = v.VehicleID AND a.EmployeeID = @employeeId
                                     AND a.FromDateLocal <= @dateLocal AND (a.ToDateLocal IS NULL OR a.ToDateLocal >= @dateLocal)) THEN 1 ELSE 0 END AS Assigned
            FROM dbo.AppVehicleMaster AS v
            WHERE v.RegistrationNormalized = @reg OR (@vehicleId IS NOT NULL AND v.VehicleID = @vehicleId)
            ORDER BY CASE WHEN v.RegistrationNormalized = @reg THEN 0 ELSE 1 END
            """, new { employeeId, dateLocal, reg = Db.Ansi(p.VehicleNormalized, 20), vehicleId = r.VehicleId }, tx, cancellationToken: ct));

        // Previous accepted (not rejected) refill of the same vehicle, chronologically before this one.
        var prev = await cn.QueryFirstOrDefaultAsync<PrevRow>(new CommandDefinition("""
            SELECT TOP (1) FuelTransactionID, DeviceCaptureTimeUtc, OdometerKm, Quantity FROM dbo.AppFuelTransaction
            WHERE FuelTransactionID <> @txId AND VerificationStatus <> 4 AND DeviceCaptureTimeUtc < @capture
              AND ((@vehicleId IS NOT NULL AND VehicleID = @vehicleId) OR (@vehicleId IS NULL AND VehicleNumberNormalized = @reg))
            ORDER BY DeviceCaptureTimeUtc DESC
            """, new { txId, capture = r.DeviceCaptureTimeUtc, vehicleId = vehicle?.VehicleID, reg = Db.Ansi(p.VehicleNormalized, 20) }, tx, cancellationToken: ct));

        var minHours = await settings.GetIntAsync(SettingKeys.FuelMinHoursBetweenRefills, 12, employeeId, ct);
        var refillsInWindow = await cn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM dbo.AppFuelTransaction
            WHERE FuelTransactionID <> @txId AND VerificationStatus <> 4 AND DeviceCaptureTimeUtc < @capture AND DeviceCaptureTimeUtc >= @from
              AND ((@vehicleId IS NOT NULL AND VehicleID = @vehicleId) OR (@vehicleId IS NULL AND VehicleNumberNormalized = @reg))
            """, new { txId, capture = r.DeviceCaptureTimeUtc, from = r.DeviceCaptureTimeUtc.AddHours(-minHours), vehicleId = vehicle?.VehicleID,
                       reg = Db.Ansi(p.VehicleNormalized, 20) }, tx, cancellationToken: ct));

        decimal? historical = null;
        if (vehicle is not null)
        {
            var h = await cn.QuerySingleAsync<(int Cnt, decimal? Avg)>(new CommandDefinition("""
                SELECT COUNT(*), AVG(EfficiencyKmPerUnit) FROM dbo.AppFuelTransaction
                WHERE VehicleID = @vehicleId AND FuelTransactionID <> @txId AND EfficiencyKmPerUnit IS NOT NULL AND VerificationStatus = 2
                """, new { vehicleId = vehicle.VehicleID, txId }, tx, cancellationToken: ct));
            if (h.Cnt >= 3) historical = h.Avg;
        }

        var dupBill = 0;
        Guid? dupBillTx = null;
        if (p.BillNormalized is { } bill)
        {
            dupBill = await cn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM dbo.AppFuelTransaction WHERE BillNumberNormalized = @bill AND FuelTransactionID <> @txId",
                new { bill = Db.Ansi(bill, 50), txId }, tx, cancellationToken: ct));
            if (dupBill > 0)
                dupBillTx = await cn.ExecuteScalarAsync<Guid?>(new CommandDefinition(
                    "SELECT TOP (1) FuelTransactionID FROM dbo.AppFuelTransaction WHERE BillNumberNormalized = @bill AND FuelTransactionID <> @txId ORDER BY RowNo",
                    new { bill = Db.Ansi(bill, 50), txId }, tx, cancellationToken: ct));
        }

        StationRow? nearest = null;
        double? nearestDistance = null;
        if (r.Location is { } loc)
        {
            var stations = await cn.QueryAsync<StationRow>(new CommandDefinition(
                "SELECT FuelStationID, StationName, Latitude, Longitude FROM dbo.AppFuelStationMaster WHERE IsActive = 1 AND Latitude IS NOT NULL AND Longitude IS NOT NULL",
                transaction: tx, cancellationToken: ct));
            foreach (var s in stations)
            {
                var dist = GeoMath.DistanceMeters(loc.Latitude, loc.Longitude, (double)s.Latitude, (double)s.Longitude);
                if (nearestDistance is null || dist < nearestDistance) { nearest = s; nearestDistance = dist; }
            }
        }
        var stationMax = await settings.GetIntAsync(SettingKeys.FuelStationMaxDistanceMeters, 500, employeeId, ct);

        var pump = dups.Sum(r.Evidence, e => e.Kind == EvidenceKind.FuelPumpDisplay);
        var others = dups.Sum(r.Evidence, e => e.Kind is not EvidenceKind.FuelPumpDisplay and not EvidenceKind.FuelSelfie);

        var ctx = new FuelCheckContext
        {
            Request = r,
            ServerReceivedUtc = serverReceivedUtc,
            Vehicle = vehicle is null ? null : new VehicleProfile(vehicle.VehicleID, vehicle.RegistrationNormalized, (FuelType)vehicle.FuelType,
                (FuelTypeSet)vehicle.AllowedFuelTypes, vehicle.TankCapacity, vehicle.ExpectedEfficiency, vehicle.Assigned == 1, vehicle.IsActive),
            Previous = prev is null ? null : new PreviousRefill(Db.Utc(prev.DeviceCaptureTimeUtc), prev.OdometerKm, prev.Quantity),
            HistoricalKmPerUnit = historical,
            RefillsWithinWindow = refillsInWindow,
            DuplicateBillNumberCount = dupBill,
            PumpImageExactDuplicates = pump.Exact,
            PumpImageNearDuplicates = pump.Near,
            OtherImageExactDuplicates = others.Exact,
            NearestStation = nearest is null ? null : new KnownStation(nearest.StationName, (double)nearest.Latitude, (double)nearest.Longitude),
            NearestStationDistanceMeters = nearestDistance,
            Tolerance = await settings.GetDecimalAsync(SettingKeys.FuelCalculationTolerance, 1.00m, employeeId, ct),
            MinHoursBetweenRefills = minHours,
            MaxDailyKm = await settings.GetIntAsync(SettingKeys.FuelMaxDailyKm, 600, employeeId, ct),
            EfficiencyDeviationPct = await settings.GetIntAsync(SettingKeys.FuelEfficiencyDeviationPct, 35, employeeId, ct),
            StationMaxDistanceMeters = stationMax,
            MinAccuracyMeters = await settings.GetIntAsync(SettingKeys.MinimumGPSAccuracyMeters, 50, employeeId, ct),
            RequireSelfie = await settings.GetBoolAsync(SettingKeys.RequireFuelSelfie, true, employeeId, ct),
            ServerOcrVehicleNumber = ocr?.VehicleNumber, ServerOcrOdometer = ocr?.Odometer, ServerOcrRate = ocr?.Rate,
            ServerOcrQuantity = ocr?.Quantity, ServerOcrAmount = ocr?.Amount
        };

        long? distance = prev is null ? null : p.OdometerKm - prev.OdometerKm;
        decimal? eff = distance is > 0 && prev!.Quantity > 0 ? Math.Round(distance.Value / prev.Quantity, 2) : null;
        if (eff is > 9_999_999m) eff = null;
        var computedAmount = Math.Round(p.Rate * p.Quantity, 2);
        var computed = new FuelComputed(
            vehicle?.VehicleID, prev?.FuelTransactionID, prev?.OdometerKm, distance, eff, computedAmount, computedAmount - p.Amount,
            nearest is not null && nearestDistance <= stationMax ? nearest.FuelStationID : null,
            nearestDistance is null ? null : Math.Round((decimal)Math.Min(nearestDistance.Value, 99_999_999), 2),
            prev is null ? null : Math.Round((r.DeviceCaptureTimeUtc - prev.DeviceCaptureTimeUtc).TotalHours, 1),
            dupBillTx);
        return (ctx, computed);
    }

    public static IEnumerable<RuleResult> FuelExtras(FuelSubmitRequest r, FuelComputed c)
    {
        if (c.HoursSinceLastRefill is { } h)
            yield return RuleResult.Pass("REFILL_INTERVAL", $"{h:0.#} h since the previous refill of this vehicle; distance {c.DistanceSinceLastKm} km.");
        foreach (var x in VerificationWriter.ManualCaptureFlags(r.Evidence)) yield return x;
    }
}
