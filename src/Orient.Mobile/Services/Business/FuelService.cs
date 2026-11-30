using System.Globalization;
using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services.Sync;

namespace Orient.Mobile.Services.Business;

/// <summary>Everything collected by the 6-step fuel wizard.</summary>
public sealed class FuelDraft
{
    public Guid FuelTransactionId { get; } = Guid.NewGuid();
    public int? VehicleId { get; set; }
    public OcrValue VehicleNumber { get; set; } = new();
    public OcrValue Odometer { get; set; } = new();
    public FuelType FuelType { get; set; } = FuelType.Diesel;
    public OcrValue Rate { get; set; } = new();
    public OcrValue Quantity { get; set; } = new();
    public OcrValue Amount { get; set; } = new();
    public OcrValue? BillNumber { get; set; }
    public string? FuelStationName { get; set; }
    public DateTime? BillDateLocal { get; set; }
    public bool ReceiptDeferred { get; set; }
    public CaptureResult? PlatePhoto { get; set; }
    public CaptureResult? OdometerPhoto { get; set; }
    public CaptureResult? PumpPhoto { get; set; }
    /// <summary>Optional "pump before refuelling" photo — evidence only (no OCR / fraud).</summary>
    public CaptureResult? PumpBeforePhoto { get; set; }
    public CaptureResult? ReceiptPhoto { get; set; }
    public CaptureResult? Selfie { get; set; }
    public FieldContext? Context { get; set; }
}

public sealed class FuelService
{
    private readonly OutboxWriter _outbox;
    private readonly EvidenceStore _evidence;
    private readonly SettingsService _settings;
    private readonly SyncEngine _sync;
    private readonly Enterprise.SecurityEventService _audit;

    public FuelService(OutboxWriter outbox, EvidenceStore evidence, SettingsService settings, SyncEngine sync, Enterprise.SecurityEventService audit)
    {
        _audit = audit;
        _outbox = outbox;
        _evidence = evidence;
        _settings = settings;
        _sync = sync;
    }

    public async Task<Guid> SubmitAsync(FuelDraft d)
    {
        var settings = await _settings.GetAsync();
        var id = d.FuelTransactionId;
        var now = DateTime.UtcNow;
        var refs = new List<EvidenceRef>();
        var rows = new List<LocalEvidence>();
        async Task Add(CaptureResult? c, EvidenceKind kind)
        {
            if (c == null) return;
            // ManualCapture is only meaningful for the auto-capture selfie: true = 20 s manual fallback, false = auto-captured.
            bool? manual = kind == EvidenceKind.FuelSelfie ? c.ManualCapture : null;
            var (r, row) = await _evidence.PrepareAsync(c.Jpeg, OwnerType.Fuel, id, kind, "image/jpeg", c.CapturedUtc, c.Quality, c.FacesDetected, c.LivenessPassed, manual);
            refs.Add(r);
            rows.Add(row);
        }
        await Add(d.PlatePhoto, EvidenceKind.FuelNumberPlate);
        await Add(d.OdometerPhoto, EvidenceKind.FuelOdometer);
        await Add(d.PumpBeforePhoto, EvidenceKind.FuelPumpBefore);
        await Add(d.PumpPhoto, EvidenceKind.FuelPumpDisplay);
        if (!d.ReceiptDeferred) await Add(d.ReceiptPhoto, EvidenceKind.FuelReceiptPhoto);
        await Add(d.Selfie, EvidenceKind.FuelSelfie);

        var req = new FuelSubmitRequest
        {
            FuelTransactionId = id, VehicleId = d.VehicleId, VehicleNumber = d.VehicleNumber, Odometer = d.Odometer, FuelType = d.FuelType,
            Rate = d.Rate, Quantity = d.Quantity, Amount = d.Amount, BillNumber = d.ReceiptDeferred ? null : d.BillNumber,
            FuelStationName = string.IsNullOrWhiteSpace(d.FuelStationName) ? null : d.FuelStationName.Trim(),
            BillDateLocal = d.ReceiptDeferred ? null : d.BillDateLocal, ReceiptDeferred = d.ReceiptDeferred,
            DeviceCaptureTimeUtc = now, Location = d.Context?.Fix, Signals = d.Context?.Signals ?? new DeviceSignals(),
            CapturedOffline = Connectivity.Current.NetworkAccess != NetworkAccess.Internet, SettingsVersion = settings.Version, Evidence = refs
        };
        var display = new LocalFuel
        {
            FuelTransactionId = id, VehicleNumber = d.VehicleNumber.FinalValue, VehicleId = d.VehicleId, FuelType = d.FuelType,
            Rate = Dec(d.Rate.FinalValue), Quantity = Dec(d.Quantity.FinalValue), Amount = Dec(d.Amount.FinalValue),
            OdometerKm = long.TryParse(d.Odometer.FinalValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var km) ? km : 0,
            FuelStationName = req.FuelStationName, ReceiptDeferred = d.ReceiptDeferred, DeviceCaptureTimeUtc = now, SyncStatus = SyncStatus.PendingUpload
        };
        await _outbox.EnqueueAsync(OutboxOperations.FuelSubmit, OwnerType.Fuel, id, req,
            $"{LocalizationManager.T("Home_NewFuel")} • {display.VehicleNumber}", rows, tx =>
            {
                tx.Insert(display);
                // Keep the cached odometer current so the next entry can warn about rollback offline.
                if (d.VehicleId.HasValue)
                {
                    var v = tx.Find<LocalVehicle>(d.VehicleId.Value);
                    if (v != null && display.OdometerKm > (v.LastOdometerKm ?? 0)) { v.LastOdometerKm = display.OdometerKm; tx.Update(v); }
                }
            });
        _sync.Trigger("fuel");
        // Device-side audit: which OCR values the employee changed (names only, never the values).
        var corrected = new (string Field, OcrValue? Value)[]
            { ("VehicleNumber", d.VehicleNumber), ("Odometer", d.Odometer), ("Rate", d.Rate), ("Quantity", d.Quantity), ("Amount", d.Amount), ("BillNumber", d.BillNumber) }
            .Where(x => x.Value?.WasCorrected == true).Select(x => x.Field).ToList();
        if (corrected.Count > 0)
            await _audit.AuditAsync("Fuel", "OcrCorrected", "FuelTransaction", id.ToString(), severity: AuditEventSeverity.Warning,
                metadata: new Dictionary<string, string?> { ["fields"] = string.Join(",", corrected) });
        return id;
    }

    /// <summary>
    /// Attaches a receipt that was deferred at submit time. Queued as FuelAttachReceipt with the SAME owner id as the
    /// FuelSubmit, so the sync engine sends it only after the fuel entry itself is confirmed by the server.
    /// </summary>
    public async Task AttachReceiptAsync(Guid fuelTransactionId, CaptureResult receipt, OcrValue? billNumber, string? stationName, DateTime? billDateLocal)
    {
        var (r, row) = await _evidence.PrepareAsync(receipt.Jpeg, OwnerType.Fuel, fuelTransactionId, EvidenceKind.FuelReceiptPhoto, "image/jpeg",
            receipt.CapturedUtc, receipt.Quality, null, null);
        var req = new FuelReceiptAttachRequest
        {
            FuelTransactionId = fuelTransactionId,
            BillNumber = billNumber is { FinalValue.Length: > 0 } ? billNumber : null,
            FuelStationName = string.IsNullOrWhiteSpace(stationName) ? null : stationName.Trim(),
            BillDateLocal = billDateLocal?.Date,
            DeviceCaptureTimeUtc = DateTime.UtcNow,
            Evidence = new[] { r }
        };
        await _outbox.EnqueueAsync(OutboxOperations.FuelAttachReceipt, OwnerType.Fuel, fuelTransactionId, req,
            $"{LocalizationManager.T("Fuel_AttachReceipt")}", new[] { row }, tx =>
            {
                var f = tx.Find<LocalFuel>(fuelTransactionId);
                if (f != null)
                {
                    f.ReceiptAttachedUtc = DateTime.UtcNow;
                    if (!string.IsNullOrWhiteSpace(req.FuelStationName)) f.FuelStationName = req.FuelStationName;
                    f.SyncStatus = SyncStatus.PendingUpload;
                    tx.Update(f);
                }
            });
        _sync.Trigger("fuel-receipt");
    }

    public static decimal Dec(string? s) =>
        decimal.TryParse((s ?? "").Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : 0m;
}
