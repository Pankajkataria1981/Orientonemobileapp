using System.Data;
using System.Globalization;
using Dapper;
using Orient.Application.Abstractions;
using Orient.Application.Rules;
using Orient.Application.Validation;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Data;

namespace Orient.Infrastructure.Verification;

public sealed record FuelRecord(FuelSubmitRequest Request, RequestValidators.ParsedFuel Parsed, int EmployeeId, DateTime ServerReceivedUtc,
    VerificationStatus Status, bool Reviewed, bool ReceiptDeferredOriginal, IReadOnlyList<EvidenceRow> Evidence);

public sealed record FuelEvaluationResult(IReadOnlyList<RuleResult> Results, int Score, RiskLevel Level, FuelComputed Computed, FuelRecord Record);

/// <summary>Loads a stored fuel transaction back into a FuelSubmitRequest and (re-)evaluates FuelFraudRules on it.</summary>
public static class FuelEvaluation
{
    private sealed class Row
    {
        public Guid FuelTransactionID { get; set; }
        public int EmployeeID { get; set; }
        public int? VehicleID { get; set; }
        public byte FuelType { get; set; }
        public string? FuelStationName { get; set; }
        public string? VehicleNumberDetected { get; set; }
        public decimal? VehicleNumberConfidence { get; set; }
        public string VehicleNumber { get; set; } = "";
        public string VehicleNumberNormalized { get; set; } = "";
        public bool VehicleNumberCorrected { get; set; }
        public byte VehicleNumberSource { get; set; }
        public string? OdometerDetected { get; set; }
        public decimal? OdometerConfidence { get; set; }
        public long OdometerKm { get; set; }
        public bool OdometerCorrected { get; set; }
        public byte OdometerSource { get; set; }
        public string? RateDetected { get; set; }
        public decimal? RateConfidence { get; set; }
        public decimal Rate { get; set; }
        public bool RateCorrected { get; set; }
        public byte RateSource { get; set; }
        public string? QuantityDetected { get; set; }
        public decimal? QuantityConfidence { get; set; }
        public decimal Quantity { get; set; }
        public bool QuantityCorrected { get; set; }
        public byte QuantitySource { get; set; }
        public string? AmountDetected { get; set; }
        public decimal? AmountConfidence { get; set; }
        public decimal Amount { get; set; }
        public bool AmountCorrected { get; set; }
        public byte AmountSource { get; set; }
        public string? BillNumberDetected { get; set; }
        public string? BillNumber { get; set; }
        public string? BillNumberNormalized { get; set; }
        public bool BillNumberCorrected { get; set; }
        public byte? BillNumberSource { get; set; }
        public DateTime? BillDateLocal { get; set; }
        public bool ReceiptDeferred { get; set; }
        public DateTime DeviceCaptureTimeUtc { get; set; }
        public DateTime ServerReceivedUtc { get; set; }
        public decimal? Latitude { get; set; }
        public decimal? Longitude { get; set; }
        public decimal? AccuracyMeters { get; set; }
        public decimal? AltitudeMeters { get; set; }
        public DateTime? FixTimeUtc { get; set; }
        public string? LocationProvider { get; set; }
        public bool? IsMockLocation { get; set; }
        public bool MockLocationAppDetected { get; set; }
        public bool DeveloperOptionsEnabled { get; set; }
        public bool RootIndicators { get; set; }
        public bool IsEmulator { get; set; }
        public bool AutoTimeEnabled { get; set; }
        public bool CapturedOffline { get; set; }
        public long SettingsVersion { get; set; }
        public byte VerificationStatus { get; set; }
        public int? ReviewedByEmployeeID { get; set; }
    }

    private static string Num(decimal d) => d.ToString(CultureInfo.InvariantCulture);

    public static async Task<FuelRecord?> LoadAsync(IDbConnection cn, IDbTransaction? tx, Guid id, CancellationToken ct)
    {
        var r = await cn.QuerySingleOrDefaultAsync<Row>(new CommandDefinition("SELECT * FROM dbo.AppFuelTransaction WHERE FuelTransactionID = @id", new { id }, tx, cancellationToken: ct));
        if (r is null) return null;
        var evidence = await EvidenceStore.ForOwnerAsync(cn, tx, OwnerType.Fuel, id, ct);
        var hasReceipt = evidence.Any(e => e.EvidenceKind is EvidenceKind.FuelReceiptPhoto or EvidenceKind.FuelReceiptPdf);
        static OcrValue Ocr(string? detected, decimal? conf, string final, bool corrected, byte source) => new()
        {
            DetectedText = detected, Confidence = (double?)conf, FinalValue = final, WasCorrected = corrected, Source = (OcrSource)source
        };
        var req = new FuelSubmitRequest
        {
            FuelTransactionId = r.FuelTransactionID, VehicleId = r.VehicleID, FuelType = (FuelType)r.FuelType, FuelStationName = r.FuelStationName,
            VehicleNumber = Ocr(r.VehicleNumberDetected, r.VehicleNumberConfidence, r.VehicleNumber, r.VehicleNumberCorrected, r.VehicleNumberSource),
            Odometer = Ocr(r.OdometerDetected, r.OdometerConfidence, r.OdometerKm.ToString(CultureInfo.InvariantCulture), r.OdometerCorrected, r.OdometerSource),
            Rate = Ocr(r.RateDetected, r.RateConfidence, Num(r.Rate), r.RateCorrected, r.RateSource),
            Quantity = Ocr(r.QuantityDetected, r.QuantityConfidence, Num(r.Quantity), r.QuantityCorrected, r.QuantitySource),
            Amount = Ocr(r.AmountDetected, r.AmountConfidence, Num(r.Amount), r.AmountCorrected, r.AmountSource),
            BillNumber = r.BillNumber is null ? null : Ocr(r.BillNumberDetected, null, r.BillNumber, r.BillNumberCorrected, r.BillNumberSource ?? 1),
            BillDateLocal = r.BillDateLocal,
            ReceiptDeferred = r.ReceiptDeferred && !hasReceipt,
            DeviceCaptureTimeUtc = Db.Utc(r.DeviceCaptureTimeUtc),
            Location = r.Latitude is null ? null : new GeoFix
            {
                Latitude = (double)r.Latitude, Longitude = (double)r.Longitude!.Value, AccuracyMeters = (double?)r.AccuracyMeters, AltitudeMeters = (double?)r.AltitudeMeters,
                FixTimeUtc = Db.Utc(r.FixTimeUtc ?? r.DeviceCaptureTimeUtc), Provider = r.LocationProvider, IsMock = r.IsMockLocation == true
            },
            Signals = new DeviceSignals
            {
                MockLocationAppDetected = r.MockLocationAppDetected, DeveloperOptionsEnabled = r.DeveloperOptionsEnabled, RootIndicators = r.RootIndicators,
                IsEmulator = r.IsEmulator, AutoTimeEnabled = r.AutoTimeEnabled
            },
            CapturedOffline = r.CapturedOffline, SettingsVersion = r.SettingsVersion,
            Evidence = evidence.Select(e => e.ToRef()).ToList()
        };
        var parsed = new RequestValidators.ParsedFuel(r.VehicleNumberNormalized, r.OdometerKm, r.Rate, r.Quantity, r.Amount, r.BillNumber, r.BillNumberNormalized);
        return new FuelRecord(req, parsed, r.EmployeeID, Db.Utc(r.ServerReceivedUtc), (VerificationStatus)r.VerificationStatus, r.ReviewedByEmployeeID is not null,
            r.ReceiptDeferred, evidence);
    }

    /// <summary>Evaluates the stored transaction, writes computed fields + risk + flags and appends one AppVerificationResult pass.</summary>
    public static async Task<FuelEvaluationResult> RunAsync(IDbConnection cn, IDbTransaction tx, RuleContextLoader loader, ISettingsProvider settings, Guid id,
        DateTime nowUtc, ImageDuplicates? dups, RuleContextLoader.ServerOcrValues? ocr, IEnumerable<RuleResult>? extra, CancellationToken ct)
    {
        var rec = await LoadAsync(cn, tx, id, ct) ?? throw new InvalidOperationException($"Fuel transaction {id} not found.");
        dups ??= await ImageDuplicates.ExactOnlyAsync(cn, tx, id, rec.Request.Evidence, ct);
        var (ctx, computed) = await loader.FuelAsync(cn, tx, rec.EmployeeId, id, rec.Request, rec.Parsed, rec.ServerReceivedUtc, dups, ocr, ct);
        var results = FuelFraudRules.Evaluate(ctx).Concat(RuleContextLoader.FuelExtras(rec.Request, computed)).ToList();

        // Deferred receipt attached later than AllowDelayedReceiptHours: accepted (data is never lost) but flagged.
        if (rec.ReceiptDeferredOriginal)
        {
            var allowed = await settings.GetIntAsync(SettingKeys.AllowDelayedReceiptHours, 48, rec.EmployeeId, ct);
            var firstReceipt = rec.Evidence.Where(e => e.EvidenceKind is EvidenceKind.FuelReceiptPhoto or EvidenceKind.FuelReceiptPdf)
                                           .Select(e => (DateTime?)e.DeclaredUtc).Min();
            var at = firstReceipt ?? nowUtc;
            if ((at - rec.Request.DeviceCaptureTimeUtc).TotalHours > allowed)
                results.Add(RuleResult.Flag(ExtraRuleCodes.ReceiptLate, 10,
                    $"Receipt {(firstReceipt is null ? "still missing" : "attached")} {(at - rec.Request.DeviceCaptureTimeUtc).TotalHours:0} h after refuelling (allowed {allowed} h)."));
        }
        if (extra is not null) results.AddRange(extra);

        var score = RiskScoring.Total(results);
        var level = RiskScoring.ToLevel(score);
        await cn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.AppFuelTransaction
               SET VehicleID = @VehicleId, PreviousFuelTransactionID = @PrevId, PreviousOdometerKm = @PrevOdo, DistanceSinceLastKm = @Distance,
                   EfficiencyKmPerUnit = @Eff, ComputedAmount = @Computed, AmountDifference = @Diff, FuelStationID = ISNULL(FuelStationID, @StationId),
                   DistanceToStationMeters = @StationDist, RiskScore = @Score, RiskLevel = @Level, Flags = @Flags
             WHERE FuelTransactionID = @Id
            """, new
        {
            Id = id, computed.VehicleId, PrevId = computed.PreviousTransactionId, PrevOdo = computed.PreviousOdometerKm, Distance = computed.DistanceSinceLastKm,
            Eff = computed.EfficiencyKmPerUnit, Computed = computed.ComputedAmount, Diff = computed.AmountDifference, StationId = computed.FuelStationId,
            StationDist = computed.DistanceToStationMeters, Score = score, Level = (byte)level, Flags = VerificationWriter.Flags(results)
        }, tx, cancellationToken: ct));
        await VerificationWriter.InsertAsync(cn, tx, OwnerType.Fuel, id, results, nowUtc, ct);
        return new FuelEvaluationResult(results, score, level, computed, rec);
    }
}
