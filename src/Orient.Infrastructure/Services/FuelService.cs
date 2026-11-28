using System.Data;
using Dapper;
using Orient.Application.Common;
using Orient.Application.Validation;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Core;
using Orient.Infrastructure.Data;
using Orient.Infrastructure.Verification;

namespace Orient.Infrastructure.Services;

/// <summary>Fuel entries (detected AND final values, device OCR rows, correction audit, computed distance/efficiency) and fuel reads.</summary>
public sealed class FuelService(IngestionSupport s, RuleContextLoader rules, EmployeeDirectory directory)
{
    private static object OcrParams(string prefix, OcrValue? o, int detectedMax) => new Dictionary<string, object?>
    {
        [prefix + "Detected"] = Db.Truncate(o?.DetectedText, detectedMax),
        [prefix + "Confidence"] = Db.Score(o?.Confidence),
        [prefix + "Corrected"] = o?.WasCorrected ?? false,
        [prefix + "Reason"] = Db.Truncate(o?.CorrectionReason, 500),
        [prefix + "Source"] = o is null ? null : (byte?)o.Source
    };

    public async Task<SubmitResult> CreateAsync(CallerContext caller, FuelSubmitRequest req, CancellationToken ct)
    {
        var now = s.Clock.UtcNow;
        var requireReason = await s.Settings.GetBoolAsync(SettingKeys.RequireCorrectionReason, true, caller.EmployeeId, ct);
        var p = RequestValidators.Validate(req, now, s.MaxEvidenceBytes, requireReason);
        if (await s.TryExistingAsync(OwnerType.Fuel, req.FuelTransactionId, caller, ct) is { } existing) return existing;
        await s.EnforceBlockingAsync(caller, req.Location, req.Signals, "Fuel entry", ct);

        try
        {
            return await Db.InTransactionAsync(s.Factory, async (cn, tx) =>
            {
                if (await OwnerTables.GetAsync(cn, tx, OwnerType.Fuel, req.FuelTransactionId, ct, lockRow: true) is { } again)
                    return await IngestionSupport.ExistingResultAsync(cn, tx, OwnerType.Fuel, req.FuelTransactionId, again, caller, ct);

                var fix = req.Location;
                var sig = req.Signals;
                var initialStatus = req.Evidence.Count > 0 ? VerificationStatus.Received : VerificationStatus.UnderVerification;
                var prm = new DynamicParameters(new
                {
                    Id = req.FuelTransactionId, Emp = caller.EmployeeId, Dev = caller.DeviceId, StationName = Db.Truncate(req.FuelStationName, 200), FuelType = (byte)req.FuelType,
                    VehicleNumber = Db.Truncate(req.VehicleNumber.FinalValue.Trim(), 30), VehicleNorm = Db.Ansi(p.VehicleNormalized, 20), Odometer = p.OdometerKm,
                    p.Rate, p.Quantity, p.Amount, Bill = Db.Truncate(p.BillNumber, 50), BillNorm = Db.Ansi(p.BillNormalized, 50), BillDate = req.BillDateLocal?.Date,
                    req.ReceiptDeferred, Capture = req.DeviceCaptureTimeUtc, Now = now, DateLocal = s.Clock.LocalDate(req.DeviceCaptureTimeUtc),
                    Lat = Db.Coord(fix?.Latitude), Lon = Db.Coord(fix?.Longitude), Acc = Db.Measure(fix?.AccuracyMeters), Alt = Db.Measure(fix?.AltitudeMeters),
                    FixTime = fix?.FixTimeUtc, Provider = Db.Ansi(Db.Truncate(fix?.Provider, 20), 20), IsMock = fix?.IsMock,
                    MockApp = sig.MockLocationAppDetected, DevOpt = sig.DeveloperOptionsEnabled, Root = sig.RootIndicators, Emu = sig.IsEmulator, AutoTime = sig.AutoTimeEnabled,
                    Battery = Db.Battery(sig.BatteryPercent), Charging = sig.IsCharging, Network = Db.Truncate(sig.NetworkType, 30), Offline = req.CapturedOffline,
                    req.SettingsVersion, Skew = IngestionSupport.ClockSkewSeconds(caller, now),
                    Status = (byte)initialStatus
                });
                prm.AddDynamicParams(OcrParams("Veh", req.VehicleNumber, 50));
                prm.AddDynamicParams(OcrParams("Odo", req.Odometer, 50));
                prm.AddDynamicParams(OcrParams("Rate", req.Rate, 50));
                prm.AddDynamicParams(OcrParams("Qty", req.Quantity, 50));
                prm.AddDynamicParams(OcrParams("Amt", req.Amount, 50));
                prm.AddDynamicParams(OcrParams("Bill", req.BillNumber, 100));
                await cn.ExecuteAsync(new CommandDefinition("""
                    INSERT dbo.AppFuelTransaction (FuelTransactionID, EmployeeID, DeviceID, FuelStationName, FuelType,
                        VehicleNumberDetected, VehicleNumberConfidence, VehicleNumber, VehicleNumberNormalized, VehicleNumberCorrected, VehicleNumberCorrectionReason, VehicleNumberSource,
                        OdometerDetected, OdometerConfidence, OdometerKm, OdometerCorrected, OdometerCorrectionReason, OdometerSource,
                        RateDetected, RateConfidence, Rate, RateCorrected, RateCorrectionReason, RateSource,
                        QuantityDetected, QuantityConfidence, Quantity, QuantityCorrected, QuantityCorrectionReason, QuantitySource,
                        AmountDetected, AmountConfidence, Amount, AmountCorrected, AmountCorrectionReason, AmountSource,
                        BillNumberDetected, BillNumberConfidence, BillNumber, BillNumberNormalized, BillNumberCorrected, BillNumberCorrectionReason, BillNumberSource,
                        BillDateLocal, ReceiptDeferred, DeviceCaptureTimeUtc, ServerReceivedUtc, TransactionDateLocal, Latitude, Longitude, AccuracyMeters, AltitudeMeters,
                        FixTimeUtc, LocationProvider, IsMockLocation, MockLocationAppDetected, DeveloperOptionsEnabled, RootIndicators, IsEmulator, AutoTimeEnabled,
                        BatteryPercent, IsCharging, NetworkType, CapturedOffline, SettingsVersion, ClockSkewSeconds, ComputedAmount, AmountDifference,
                        VerificationStatus, UpdatedUtc)
                    VALUES (@Id, @Emp, @Dev, @StationName, @FuelType,
                        @VehDetected, @VehConfidence, @VehicleNumber, @VehicleNorm, @VehCorrected, @VehReason, @VehSource,
                        @OdoDetected, @OdoConfidence, @Odometer, @OdoCorrected, @OdoReason, @OdoSource,
                        @RateDetected, @RateConfidence, @Rate, @RateCorrected, @RateReason, @RateSource,
                        @QtyDetected, @QtyConfidence, @Quantity, @QtyCorrected, @QtyReason, @QtySource,
                        @AmtDetected, @AmtConfidence, @Amount, @AmtCorrected, @AmtReason, @AmtSource,
                        @BillDetected, @BillConfidence, @Bill, @BillNorm, @BillCorrected, @BillReason, @BillSource,
                        @BillDate, @ReceiptDeferred, @Capture, @Now, @DateLocal, @Lat, @Lon, @Acc, @Alt,
                        @FixTime, @Provider, @IsMock, @MockApp, @DevOpt, @Root, @Emu, @AutoTime,
                        @Battery, @Charging, @Network, @Offline, @SettingsVersion, @Skew, ROUND(@Rate * @Quantity, 2), ROUND(@Rate * @Quantity, 2) - @Amount,
                        @Status, @Now)
                    """, prm, tx, cancellationToken: ct));

                await EvidenceStore.DeclareAsync(cn, tx, OwnerType.Fuel, req.FuelTransactionId, caller.EmployeeId, req.Evidence, ct);
                await WriteDeviceOcrAsync(cn, tx, req.FuelTransactionId, caller.EmployeeId, new (string, OcrValue?, string)[]
                {
                    ("VehicleNumber", req.VehicleNumber, p.VehicleNormalized), ("Odometer", req.Odometer, p.OdometerKm.ToString()),
                    ("Rate", req.Rate, p.Rate.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ("Quantity", req.Quantity, p.Quantity.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ("Amount", req.Amount, p.Amount.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("BillNumber", req.BillNumber, p.BillNormalized ?? "")
                }, ct);

                var eval = await FuelEvaluation.RunAsync(cn, tx, rules, s.Settings, req.FuelTransactionId, now, null, null, null, ct);
                var status = initialStatus;
                await OpsWriter.TimelineAsync(cn, tx, caller.EmployeeId, ActivityType.FuelEntry, req.DeviceCaptureTimeUtc, s.Clock.LocalDate(req.DeviceCaptureTimeUtc),
                    $"Fuel {p.Quantity:0.###} {FuelMath.UnitFor(req.FuelType)} for {p.VehicleNormalized} (₹{p.Amount:0.00})", caller.DeviceId, fix?.Latitude, fix?.Longitude,
                    OwnerType.Fuel, req.FuelTransactionId, status, req.Evidence.Count, ct);
                return new SubmitResult
                {
                    Id = req.FuelTransactionId, Status = status, ServerReceivedUtc = now, MissingEvidenceIds = req.Evidence.Select(e => e.EvidenceId).ToList(),
                    Warnings = IngestionSupport.Warnings(eval.Results)
                };
            }, ct);
        }
        catch (Exception ex) when (SqlErrorClassifier.IsUniqueViolation(ex))
        {
            var replay = await s.TryExistingAsync(OwnerType.Fuel, req.FuelTransactionId, caller, ct);
            if (replay is null) throw;
            return replay;
        }
    }

    /// <summary>Device OCR per field (AppFuelOCRResult, Source Device) and every employee correction (AppFuelCorrectionAudit, stage Device).</summary>
    private static async Task WriteDeviceOcrAsync(IDbConnection cn, IDbTransaction tx, Guid id, int employeeId, IEnumerable<(string Field, OcrValue? Value, string Normalized)> fields, CancellationToken ct)
    {
        foreach (var (field, o, normalized) in fields)
        {
            if (o is null) continue;
            if (o.DetectedText is not null || o.Confidence is not null)
            {
                var detectedNorm = field == "VehicleNumber" ? VehicleNumber.Normalize(o.DetectedText)
                    : field == "BillNumber" ? RequestValidators.NormalizeBill(o.DetectedText)
                    : Application.Rules.FuelFraudRules.TryParseDecimal(o.DetectedText, out var d) ? d.ToString(System.Globalization.CultureInfo.InvariantCulture) : o.DetectedText?.Trim();
                await cn.ExecuteAsync(new CommandDefinition("""
                    INSERT dbo.AppFuelOCRResult (FuelTransactionID, FieldName, Source, DetectedText, NormalizedValue, Confidence, AgreesWithFinal, ModelName)
                    VALUES (@id, @field, @source, @detected, @norm, @conf, @agrees, @model)
                    """, new
                {
                    id, field = Db.Ansi(field, 30), source = (byte)o.Source, detected = Db.Truncate(o.DetectedText, 200), norm = Db.Truncate(detectedNorm, 100),
                    conf = Db.Score(o.Confidence), agrees = detectedNorm is null ? (bool?)null : string.Equals(detectedNorm, normalized, StringComparison.OrdinalIgnoreCase),
                    model = Db.Ansi(o.Source == OcrSource.Device ? "device-ocr" : null, 100)
                }, tx, cancellationToken: ct));
            }
            if (o.WasCorrected)
                await cn.ExecuteAsync(new CommandDefinition("""
                    INSERT dbo.AppFuelCorrectionAudit (FuelTransactionID, FieldName, DetectedValue, OldValue, NewValue, Reason, CorrectionStage, CorrectedByEmployeeID)
                    VALUES (@id, @field, @detected, @detected, @final, @reason, 'Device', @emp)
                    """, new { id, field = Db.Ansi(field, 30), detected = Db.Truncate(o.DetectedText, 200), final = Db.Truncate(o.FinalValue, 200),
                               reason = Db.Truncate(o.CorrectionReason, 500), emp = employeeId }, tx, cancellationToken: ct));
        }
    }

    /// <summary>
    /// Attaches a deferred receipt (photo/PDF) to an existing fuel transaction. Idempotent on evidence ids. Late receipts (beyond
    /// AllowDelayedReceiptHours) are accepted and flagged RECEIPT_LATE; the duplicate-receipt rule is re-run with the new bill number.
    /// </summary>
    public async Task<SubmitResult> AttachReceiptAsync(CallerContext caller, Guid id, FuelReceiptAttachRequest req, CancellationToken ct)
    {
        var now = s.Clock.UtcNow;
        var requireReason = await s.Settings.GetBoolAsync(SettingKeys.RequireCorrectionReason, true, caller.EmployeeId, ct);
        var (bill, billNorm) = RequestValidators.Validate(req, id, now, s.MaxEvidenceBytes, requireReason);
        return await Db.InTransactionAsync(s.Factory, async (cn, tx) =>
        {
            var owner = await OwnerTables.GetAsync(cn, tx, OwnerType.Fuel, id, ct, lockRow: true) ?? throw OrientApiException.NotFound("Fuel entry not found. Upload the fuel entry first.");
            if (owner.EmployeeId != caller.EmployeeId) throw OrientApiException.Conflict("This fuel entry belongs to another employee.");
            var declared = (await EvidenceStore.ForOwnerAsync(cn, tx, OwnerType.Fuel, id, ct)).Select(e => e.EvidenceID).ToHashSet();
            if (req.Evidence.All(e => declared.Contains(e.EvidenceId)))
                return await IngestionSupport.ExistingResultAsync(cn, tx, OwnerType.Fuel, id, owner, caller, ct);

            await EvidenceStore.DeclareAsync(cn, tx, OwnerType.Fuel, id, caller.EmployeeId, req.Evidence, ct);
            if (bill is not null)
            {
                var prm = new DynamicParameters(new { id, Bill = Db.Truncate(bill, 50), BillNorm = Db.Ansi(billNorm, 50) });
                prm.AddDynamicParams(OcrParams("Bill", req.BillNumber, 100));
                await cn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.AppFuelTransaction SET BillNumberDetected = @BillDetected, BillNumberConfidence = @BillConfidence, BillNumber = @Bill,
                           BillNumberNormalized = @BillNorm, BillNumberCorrected = @BillCorrected, BillNumberCorrectionReason = @BillReason, BillNumberSource = @BillSource
                    WHERE FuelTransactionID = @id
                    """, prm, tx, cancellationToken: ct));
                await WriteDeviceOcrAsync(cn, tx, id, caller.EmployeeId, new (string, OcrValue?, string)[] { ("BillNumber", req.BillNumber, billNorm ?? "") }, ct);
            }
            await cn.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.AppFuelTransaction
                   SET FuelStationName = ISNULL(@station, FuelStationName), BillDateLocal = ISNULL(@billDate, BillDateLocal),
                       VerificationStatus = CASE WHEN ReviewedByEmployeeID IS NULL AND VerificationStatus <> 4 THEN 0 ELSE VerificationStatus END, UpdatedUtc = @now
                 WHERE FuelTransactionID = @id
                """, new { id, station = Db.Truncate(req.FuelStationName, 200), billDate = req.BillDateLocal?.Date, now }, tx, cancellationToken: ct));
            var eval = await FuelEvaluation.RunAsync(cn, tx, rules, s.Settings, id, now, null, null, null, ct);
            var after = await OwnerTables.GetAsync(cn, tx, OwnerType.Fuel, id, ct) ?? owner;
            await OpsWriter.TimelineAsync(cn, tx, caller.EmployeeId, ActivityType.ReceiptUpload, req.DeviceCaptureTimeUtc, s.Clock.LocalDate(req.DeviceCaptureTimeUtc),
                "Fuel receipt attached", caller.DeviceId, refType: OwnerType.Fuel, refId: id, status: after.Status,
                evidenceCount: req.Evidence.Count, ct: ct);
            return new SubmitResult
            {
                Id = id, Status = after.Status, ServerReceivedUtc = now, MissingEvidenceIds = await EvidenceStore.MissingAsync(cn, tx, OwnerType.Fuel, id, ct),
                Warnings = IngestionSupport.Warnings(eval.Results)
            };
        }, ct);
    }

    // ------------------------------------------------------------------ Reads
    private sealed class FuelRow
    {
        public Guid FuelTransactionID { get; set; }
        public string VehicleNumber { get; set; } = "";
        public byte FuelType { get; set; }
        public decimal Rate { get; set; }
        public decimal Quantity { get; set; }
        public decimal Amount { get; set; }
        public long OdometerKm { get; set; }
        public long? DistanceSinceLastKm { get; set; }
        public decimal? EfficiencyKmPerUnit { get; set; }
        public string? FuelStationName { get; set; }
        public DateTime DeviceCaptureTimeUtc { get; set; }
        public byte VerificationStatus { get; set; }
        public byte RiskLevel { get; set; }
        public int RiskScore { get; set; }
        public string? Flags { get; set; }
        public bool ReceiptDeferred { get; set; }
        public int ReceiptCount { get; set; }
    }

    public async Task<IReadOnlyList<FuelTransactionDto>> MineAsync(CallerContext caller, DateTime? fromUtc, DateTime? toUtc, CancellationToken ct)
    {
        var (from, to) = AttendanceDutyService.Range(fromUtc, toUtc, s.Clock.UtcNow, 92, 366);
        var delayHours = await s.Settings.GetIntAsync(SettingKeys.AllowDelayedReceiptHours, 48, caller.EmployeeId, ct);
        using var cn = await s.Factory.OpenAsync(ct);
        var rows = await cn.QueryAsync<FuelRow>(new CommandDefinition("""
            SELECT TOP (1000) f.FuelTransactionID, f.VehicleNumber, f.FuelType, f.Rate, f.Quantity, f.Amount, f.OdometerKm, f.DistanceSinceLastKm, f.EfficiencyKmPerUnit,
                   f.FuelStationName, f.DeviceCaptureTimeUtc, f.VerificationStatus, f.RiskLevel, f.RiskScore, f.Flags, f.ReceiptDeferred,
                   (SELECT COUNT(*) FROM dbo.AppEvidence AS e WHERE e.OwnerType = 4 AND e.OwnerID = f.FuelTransactionID AND e.Kind IN (23, 24) AND e.ReceivedUtc IS NOT NULL) AS ReceiptCount
            FROM dbo.AppFuelTransaction AS f
            WHERE f.EmployeeID = @me AND f.DeviceCaptureTimeUtc >= @from AND f.DeviceCaptureTimeUtc < @to
            ORDER BY f.DeviceCaptureTimeUtc DESC
            """, new { me = caller.EmployeeId, from, to }, cancellationToken: ct));
        return rows.Select(r => new FuelTransactionDto
        {
            FuelTransactionId = r.FuelTransactionID, VehicleNumber = r.VehicleNumber, FuelType = (FuelType)r.FuelType, Rate = r.Rate, Quantity = r.Quantity, Amount = r.Amount,
            OdometerKm = r.OdometerKm, DistanceSinceLastKm = r.DistanceSinceLastKm, EfficiencyKmPerUnit = r.EfficiencyKmPerUnit, FuelStationName = r.FuelStationName,
            DeviceCaptureTimeUtc = Db.Utc(r.DeviceCaptureTimeUtc), Status = (VerificationStatus)r.VerificationStatus, Risk = (RiskLevel)r.RiskLevel, RiskScore = r.RiskScore,
            Flags = VerificationWriter.FlagList(r.Flags),
            ReceiptPending = r.ReceiptDeferred && r.ReceiptCount == 0,
            ReceiptDueUtc = r.ReceiptDeferred ? Db.Utc(r.DeviceCaptureTimeUtc).AddHours(delayHours) : null
        }).ToList();
    }

    private sealed class VehicleRow
    {
        public int VehicleID { get; set; }
        public string RegistrationNumber { get; set; } = "";
        public string? MakeModel { get; set; }
        public byte FuelType { get; set; }
        public byte AllowedFuelTypes { get; set; }
        public decimal? TankCapacity { get; set; }
        public long? LastOdometerKm { get; set; }
    }

    private const string VehicleSelect = """
        SELECT v.VehicleID, v.RegistrationNumber, v.MakeModel, v.FuelType, v.AllowedFuelTypes, v.TankCapacity,
               COALESCE((SELECT TOP (1) f.OdometerKm FROM dbo.AppFuelTransaction AS f WHERE f.VehicleID = v.VehicleID AND f.VerificationStatus <> 4
                         ORDER BY f.DeviceCaptureTimeUtc DESC), v.LastAcceptedOdometerKm) AS LastOdometerKm
        FROM dbo.AppVehicleMaster AS v
        """;

    private static VehicleDto Map(VehicleRow r) => new()
    {
        VehicleId = r.VehicleID, RegistrationNumber = r.RegistrationNumber, MakeModel = r.MakeModel, FuelType = (FuelType)r.FuelType,
        AllowedFuelTypes = r.AllowedFuelTypes, TankCapacity = r.TankCapacity, LastOdometerKm = r.LastOdometerKm
    };

    public async Task<IReadOnlyList<VehicleDto>> VehiclesAsync(CallerContext caller, CancellationToken ct)
    {
        using var cn = await s.Factory.OpenAsync(ct);
        var rows = await cn.QueryAsync<VehicleRow>(new CommandDefinition(VehicleSelect + """
             WHERE v.IsActive = 1 AND EXISTS (SELECT 1 FROM dbo.AppVehicleAssignment AS a WHERE a.VehicleID = v.VehicleID AND a.EmployeeID = @me
                                              AND a.FromDateLocal <= @today AND (a.ToDateLocal IS NULL OR a.ToDateLocal >= @today))
             ORDER BY v.RegistrationNumber
            """, new { me = caller.EmployeeId, today = s.Clock.TodayLocal() }, cancellationToken: ct));
        return rows.Select(Map).ToList();
    }

    /// <summary>
    /// Normalised registration numbers of every active fleet vehicle. Returned as plate strings only (no make/model,
    /// odometer or assignment) so the device can correct an OCR plate read toward a real company plate even when the
    /// vehicle is not assigned to this driver. The assigned-list check (flag-for-review) is unaffected.
    /// </summary>
    public async Task<IReadOnlyList<string>> VehiclePlatesAsync(CancellationToken ct)
    {
        using var cn = await s.Factory.OpenAsync(ct);
        var regs = await cn.QueryAsync<string>(new CommandDefinition(
            "SELECT RegistrationNumber FROM dbo.Vehicle WHERE IsActive = 1", cancellationToken: ct));
        return regs.Select(VehicleNumber.Normalize).Where(p => p.Length >= 6).Distinct().ToList();
    }

    /// <summary>Latest known odometer (latest non-rejected fuel entry, else last accepted). Assigned employees, or fuel.view holders.</summary>
    public async Task<long?> LastOdometerAsync(CallerContext caller, int vehicleId, CancellationToken ct)
    {
        using var cn = await s.Factory.OpenAsync(ct);
        var row = await cn.QuerySingleOrDefaultAsync<VehicleRow>(new CommandDefinition(VehicleSelect + " WHERE v.VehicleID = @vehicleId", new { vehicleId }, cancellationToken: ct))
                  ?? throw OrientApiException.NotFound("Vehicle not found.");
        if (!caller.Has(Permissions.FuelView))
        {
            var assigned = await cn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM dbo.AppVehicleAssignment WHERE VehicleID = @vehicleId AND EmployeeID = @me AND (ToDateLocal IS NULL OR ToDateLocal >= @from)",
                new { vehicleId, me = caller.EmployeeId, from = s.Clock.TodayLocal().AddDays(-30) }, cancellationToken: ct));
            if (assigned == 0) throw OrientApiException.Forbidden("This vehicle is not assigned to you.");
        }
        return row.LastOdometerKm;
    }

    private sealed class AlertRow
    {
        public long FuelFraudAlertID { get; set; }
        public Guid FuelTransactionID { get; set; }
        public string RuleCode { get; set; } = "";
        public string Explanation { get; set; } = "";
        public int ScoreContribution { get; set; }
        public byte RiskLevel { get; set; }
        public DateTime CreatedUtc { get; set; }
        public byte Status { get; set; }
    }

    public async Task<IReadOnlyList<FraudAlertDto>> AlertsAsync(CallerContext caller, bool openOnly, int take, CancellationToken ct)
    {
        using var cn = await s.Factory.OpenAsync(ct);
        var p = new DynamicParameters(EmployeeDirectory.ScopeParams(caller));
        p.Add("openOnly", openOnly);
        p.Add("take", Math.Clamp(take, 1, 1000));
        var rows = await cn.QueryAsync<AlertRow>(new CommandDefinition($"""
            SELECT TOP (@take) a.FuelFraudAlertID, a.FuelTransactionID, a.RuleCode, a.Explanation, a.ScoreContribution, a.RiskLevel, a.CreatedUtc, a.Status
            FROM dbo.AppFuelFraudAlert AS a
            JOIN dbo.AppFuelTransaction AS f ON f.FuelTransactionID = a.FuelTransactionID
            JOIN dbo.AppEmployee AS e ON e.EmployeeID = f.EmployeeID
            WHERE (@openOnly = 0 OR a.Status IN (1, 2)) AND {EmployeeDirectory.ScopePredicate("e")}
            ORDER BY a.CreatedUtc DESC
            """, p, cancellationToken: ct));
        return rows.Select(r => new FraudAlertDto
        {
            AlertId = r.FuelFraudAlertID, FuelTransactionId = r.FuelTransactionID, RuleCode = r.RuleCode, Explanation = r.Explanation,
            ScoreContribution = r.ScoreContribution, Risk = (RiskLevel)r.RiskLevel, CreatedUtc = Db.Utc(r.CreatedUtc), Status = (AlertStatus)r.Status
        }).ToList();
    }

    public Task<SubmitResult> VerifyAsync(CallerContext caller, Guid id, ReviewDecisionRequest req, CancellationToken ct) =>
        ReviewService.DecideAsync(s, directory, caller, OwnerType.Fuel, id, req, Permissions.FuelVerify, ct);
}
