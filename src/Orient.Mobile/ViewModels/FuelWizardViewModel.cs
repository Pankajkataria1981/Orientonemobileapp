using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Core;
using Orient.Mobile.Core.Ocr;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services;
using Orient.Mobile.Services.Business;
using OdoWarn = Orient.Mobile.Core.Ocr.OdometerWarning;

namespace Orient.Mobile.ViewModels;

/// <summary>
/// Six-step fuel wizard: 1 plate → 2 fuel type + pump display → 3 odometer → 4 receipt (or deferred) → 5 auto selfie →
/// 6 confirmation. Every OCR value is editable (subject to EnableManualCorrection); changes need a reason when
/// RequireCorrectionReason. OCR never invents values: when nothing is read or OCR is unavailable the employee types it.
/// </summary>
public sealed partial class FuelWizardViewModel : BaseViewModel
{
    public override string? MenuKey => MenuKeys.Fuel;

    public const int StepCount = 6;

    private readonly SettingsService _settings;
    private readonly DataRefreshService _refresh;
    private readonly CaptureService _capture;
    private readonly IOcrService _ocr;
    private readonly ServerOcrClient _serverOcr;
    private readonly FuelService _fuel;
    private readonly VoiceGuidanceService _voice;
    private readonly IPlatformPermissions _permissions;
    private Dictionary<string, int> _vehicleIndex = new();
    private IReadOnlySet<string> _fleetPlates = new HashSet<string>();
    private List<LocalVehicle> _vehicles = new();
    private bool _loaded;
    private FuelDraft _draft = new();

    public FuelWizardViewModel(SettingsService settings, DataRefreshService refresh, CaptureService capture, IOcrService ocr,
        ServerOcrClient serverOcr, FuelService fuel, VoiceGuidanceService voice, IPlatformPermissions permissions, FieldContextService field)
    {
        _settings = settings;
        _refresh = refresh;
        _capture = capture;
        _ocr = ocr;
        _serverOcr = serverOcr;
        _fuel = fuel;
        _voice = voice;
        _permissions = permissions;
        Location = new LocationPanel(field);
        Func<bool> requireReason = () => _settings.Current.GetBool(SettingKeys.RequireCorrectionReason);
        Func<bool> allowEdit = () => _settings.Current.GetBool(SettingKeys.EnableManualCorrection);
        Plate = new OcrField(requireReason, allowEdit);
        Odometer = new OcrField(requireReason, allowEdit);
        Rate = new OcrField(requireReason, allowEdit);
        Quantity = new OcrField(requireReason, allowEdit);
        Amount = new OcrField(requireReason, allowEdit);
        BillNumber = new OcrField(requireReason, allowEdit);
        foreach (var f in new[] { Plate, Odometer, Rate, Quantity, Amount })
            f.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(OcrField.Value)) Revalidate(); };
        foreach (var t in Enum.GetValues<FuelType>()) FuelTypes.Add(new Option<FuelType>(t, LocalizationManager.T("FuelType_" + t)));
        _selectedFuelType = FuelTypes.First(f => f.Value == FuelType.Diesel);
    }

    public LocationPanel Location { get; }
    public OcrField Plate { get; }
    public OcrField Odometer { get; }
    public OcrField Rate { get; }
    public OcrField Quantity { get; }
    public OcrField Amount { get; }
    public OcrField BillNumber { get; }
    public ObservableCollection<Option<FuelType>> FuelTypes { get; } = new();

    [ObservableProperty] private int _step = 1;
    [ObservableProperty] private Option<FuelType> _selectedFuelType;
    [ObservableProperty] private byte[]? _platePhoto;
    [ObservableProperty] private byte[]? _odometerPhoto;
    [ObservableProperty] private byte[]? _pumpPhoto;
    [ObservableProperty] private byte[]? _receiptPhoto;
    [ObservableProperty] private byte[]? _selfiePhoto;
    [ObservableProperty] private string? _vehicleMessage;
    [ObservableProperty] private bool _vehicleWarning;
    [ObservableProperty] private string? _odometerMessage;
    [ObservableProperty] private bool _odometerWarning;
    [ObservableProperty] private string? _consistencyMessage;
    [ObservableProperty] private bool _consistencyWarning;
    [ObservableProperty] private bool _receiptDeferred;
    [ObservableProperty] private bool _deferAllowed;
    [ObservableProperty] private string? _deferText;
    /// <summary>true = hand-written receipt (OCR not trusted, manual entry); false = computer-generated/printed (OCR pre-fills).</summary>
    [ObservableProperty] private bool _receiptHandwritten;
    [ObservableProperty] private DateTime _billDate = DateTime.Today;
    [ObservableProperty] private string? _stationName;
    [ObservableProperty] private string? _ocrNotice;
    [ObservableProperty] private bool _selfieRequired = true;
    [ObservableProperty] private string? _selfieNote;
    [ObservableProperty] private string? _summary;
    private long? _lastOdometer;
    private bool _odometerRollback;
    private int? _vehicleId;

    public double Progress => Step / (double)StepCount;
    public string StepTitle => LocalizationManager.F("Fuel_Step", Step) + " — " + LocalizationManager.T("Fuel_Step" + Step);
    public bool IsStep1 => Step == 1;
    public bool IsStep2 => Step == 2;
    public bool IsStep3 => Step == 3;
    public bool IsStep4 => Step == 4;
    public bool IsStep5 => Step == 5;
    public bool IsStep6 => Step == 6;
    public bool CanGoBack => Step > 1;
    public bool ShowNext => Step < StepCount;
    public string UnitText => FuelMath.UnitFor(SelectedFuelType.Value);

    partial void OnStepChanged(int value)
    {
        foreach (var p in new[] { nameof(Progress), nameof(StepTitle), nameof(IsStep1), nameof(IsStep2), nameof(IsStep3), nameof(IsStep4),
                     nameof(IsStep5), nameof(IsStep6), nameof(CanGoBack), nameof(ShowNext) })
            OnPropertyChanged(p);
        ErrorMessage = null;
        _ = _voice.SpeakKeyAsync(value switch
        {
            1 => "Voice_FuelPlate", 2 => "Voice_FuelPump", 3 => "Voice_FuelOdometer", 4 => "Voice_FuelReceipt", 5 => "Voice_FuelSelfie", _ => "Voice_FuelConfirm"
        });
        if (value == 6) BuildSummary();
    }

    partial void OnSelectedFuelTypeChanged(Option<FuelType> value)
    {
        OnPropertyChanged(nameof(UnitText));
        Revalidate();
    }

    public override async Task OnAppearingAsync()
    {
        if (_loaded) return;
        _loaded = true;
        var s = await _settings.GetAsync();
        _vehicles = await _refresh.GetVehiclesAsync();
        _vehicleIndex = _vehicles.GroupBy(v => v.RegistrationNormalized).ToDictionary(g => g.Key, g => g.First().VehicleId);
        _fleetPlates = _refresh.GetFleetPlates();
        var deferHours = s.GetInt(SettingKeys.AllowDelayedReceiptHours, 0, 720);
        DeferAllowed = deferHours > 0;
        DeferText = LocalizationManager.F("Fuel_DeferReceipt", deferHours);
        SelfieRequired = s.GetBool(SettingKeys.RequireFuelSelfie);
        if (!s.GetBool(SettingKeys.EnableDeviceOCR) || !_ocr.IsAvailable) OcrNotice = LocalizationManager.T("Fuel_OcrUnavailable");
        _ = _voice.SpeakKeyAsync("Voice_FuelPlate");
        if (await _permissions.RequestForegroundLocationAsync()) _ = Location.AcquireAsync();
    }

    /// <summary>OCR master switch. On-device OCR additionally needs the ML Kit model present (<see cref="OcrEnabled"/>);
    /// server OCR needs only connectivity (handled inside <see cref="ServerOcrClient"/>).</summary>
    private bool AnyOcrEnabled => _settings.Current.GetBool(SettingKeys.EnableDeviceOCR);
    private bool OcrEnabled => AnyOcrEnabled && _ocr.IsAvailable;

    private async Task<IReadOnlyList<OcrLine>> ReadAsync(byte[] jpeg)
    {
        if (!OcrEnabled) return Array.Empty<OcrLine>();
        InfoMessage = LocalizationManager.T("Fuel_Reading");
        try { return await _ocr.RecognizeAsync(jpeg, CancellationToken.None); }
        finally { InfoMessage = null; }
    }

    /// <summary>
    /// Capture-time server OCR — the ACCURATE pre-fill while online. Returns null (so the caller uses on-device OCR) when
    /// OCR is off, the phone is offline, or the server model is unavailable/read nothing.
    /// </summary>
    private async Task<ServerOcrResponse?> ReadServerAsync(ServerOcrKind kind, byte[] jpeg)
    {
        if (!AnyOcrEnabled) return null;
        InfoMessage = LocalizationManager.T("Fuel_Reading");
        try { return await _serverOcr.TryReadAsync(kind, jpeg, CancellationToken.None); }
        finally { InfoMessage = null; }
    }

    private static string NumStr(decimal v) => v.ToString("0.####", CultureInfo.InvariantCulture);
    private static OcrCandidate? NumCand(decimal? value, double? conf) => value is { } v && v > 0 ? new OcrCandidate(NumStr(v), NumStr(v), conf) : null;
    private static OcrCandidate? TextCand(string? value, double? conf) =>
        string.IsNullOrWhiteSpace(value) ? null : new OcrCandidate(value!.Trim(), value!.Trim(), conf);

    /// <summary>
    /// #5 — don't silently keep a dubious read. When OCR is on and the read was missing, low-confidence, or the pump
    /// values don't reconcile, offer to retake the photo (vs. keep the pre-fill and type/correct it). Returns true when
    /// the employee chose to retake. When OCR is off the employee types everything, so there is nothing to retake.
    /// </summary>
    private async Task<bool> ShouldRetakeAsync(bool anythingRead, bool lowConfidence, bool inconsistent)
    {
        if (!AnyOcrEnabled) return false;
        if (anythingRead && !lowConfidence && !inconsistent) return false;
        var reasonKey = !anythingRead ? "Fuel_RetakeNothing" : inconsistent ? "Fuel_RetakeInconsistent" : "Fuel_RetakeLowConfidence";
        return await Dialogs.ConfirmAsync(LocalizationManager.T(reasonKey),
            accept: LocalizationManager.T("Fuel_Recapture"), cancel: LocalizationManager.T("Fuel_KeepTyping"));
    }

    // ------------------------------------------------------------------ step 1: plate

    [RelayCommand]
    private Task CapturePlateAsync() => RunAsync(async () =>
    {
        while (true)
        {
            var r = await _capture.CaptureAsync(new CaptureRequest(CaptureMode.Document, EvidenceKind.FuelNumberPlate, "Fuel_CapturePlate", "Fuel_AimPlate", Roi: CaptureRoi.Plate));
            if (r == null) return;
            _draft.PlatePhoto = r;
            PlatePhoto = r.Jpeg;

            // Accurate path: the server vision model reads the plate, then the fleet matcher snaps it to a real registration.
            var server = await ReadServerAsync(ServerOcrKind.NumberPlate, r.OcrJpeg);
            if (server?.VehicleNumber is { Length: > 0 } plateText)
            {
                var parsedS = PlateParser.Parse(new[] { new OcrLine(plateText, server.Confidence) }, _vehicleIndex, _fleetPlates);
                var cand = parsedS.Best ?? new OcrCandidate(VehicleNumber.Normalize(plateText), plateText, server.Confidence);
                Plate.SetFromOcr(cand, _settings.Current.MinOcrConfidence, OcrSource.Server);
                OcrNotice = Plate.LowConfidence ? LocalizationManager.T("Fuel_OcrLowConfidence") : null;
            }
            else
            {
                // Offline / server unavailable: on-device OCR.
                var lines = await ReadAsync(r.OcrJpeg);
                var parsed = PlateParser.Parse(lines, _vehicleIndex, _fleetPlates);
                Plate.SetFromOcr(parsed.Best, _settings.Current.MinOcrConfidence);
                OcrNotice = !OcrEnabled ? LocalizationManager.T("Fuel_OcrUnavailable") : parsed.Best == null ? LocalizationManager.T("Fuel_OcrNothing")
                    : Plate.LowConfidence ? LocalizationManager.T("Fuel_OcrLowConfidence") : null;
            }
            Revalidate();
            if (!await ShouldRetakeAsync(Plate.HasDetected, Plate.LowConfidence, inconsistent: false)) return;
        }
    });

    // ------------------------------------------------------------------ step 3: odometer

    [RelayCommand]
    private Task CaptureOdometerAsync() => RunAsync(async () =>
    {
        while (true)
        {
            var r = await _capture.CaptureAsync(new CaptureRequest(CaptureMode.Document, EvidenceKind.FuelOdometer, "Fuel_CaptureOdometer", "Fuel_AimOdometer", Roi: CaptureRoi.Odometer));
            if (r == null) return;
            _draft.OdometerPhoto = r;
            OdometerPhoto = r.Jpeg;

            // Accurate path: server vision model reads the total-km odometer.
            var server = await ReadServerAsync(ServerOcrKind.Odometer, r.OcrJpeg);
            if (server?.Odometer is { } odo && odo > 0)
            {
                var km = ((long)odo).ToString(CultureInfo.InvariantCulture);
                Odometer.SetFromOcr(new OcrCandidate(km, km, server.Confidence), _settings.Current.MinOcrConfidence, OcrSource.Server);
                OcrNotice = Odometer.LowConfidence ? LocalizationManager.T("Fuel_OcrLowConfidence") : null;
            }
            else
            {
                var candidates = OdometerParser.Parse(await ReadAsync(r.OcrJpeg));
                // Prefer a candidate consistent with the last known reading.
                var best = _lastOdometer is long last ? candidates.FirstOrDefault(c => long.Parse(c.Value, CultureInfo.InvariantCulture) >= last) ?? candidates.FirstOrDefault()
                                                      : candidates.FirstOrDefault();
                Odometer.SetFromOcr(best, _settings.Current.MinOcrConfidence);
                OcrNotice = !OcrEnabled ? LocalizationManager.T("Fuel_OcrUnavailable") : best == null ? LocalizationManager.T("Fuel_OcrNothing")
                    : Odometer.LowConfidence ? LocalizationManager.T("Fuel_OcrLowConfidence") : null;
            }
            Revalidate();
            // A reading below the last accepted odometer (rollback) is almost always a misread (e.g. a dropped digit) —
            // offer retake/type even at high OCR confidence.
            if (!await ShouldRetakeAsync(Odometer.HasDetected, Odometer.LowConfidence, inconsistent: _odometerRollback)) return;
        }
    });

    // ------------------------------------------------------------------ step 2: pump display

    [RelayCommand]
    private Task CapturePumpAsync() => RunAsync(async () =>
    {
        while (true)
        {
            var r = await _capture.CaptureAsync(new CaptureRequest(CaptureMode.Document, EvidenceKind.FuelPumpDisplay, "Fuel_CapturePump", "Fuel_AimPump", Roi: CaptureRoi.PumpDisplay));
            if (r == null) return;
            _draft.PumpPhoto = r;
            PumpPhoto = r.Jpeg;
            var minConf = _settings.Current.MinOcrConfidence;

            // Accurate path: server vision model reads rate / quantity / amount off the dispenser display.
            var server = await ReadServerAsync(ServerOcrKind.PumpDisplay, r.OcrJpeg);
            if (server != null && (server.Rate is > 0 || server.Quantity is > 0 || server.Amount is > 0))
            {
                Rate.SetFromOcr(NumCand(server.Rate, server.Confidence), minConf, OcrSource.Server);
                Quantity.SetFromOcr(NumCand(server.Quantity, server.Confidence), minConf, OcrSource.Server);
                Amount.SetFromOcr(NumCand(server.Amount, server.Confidence), minConf, OcrSource.Server);
                OcrNotice = Rate.LowConfidence || Quantity.LowConfidence || Amount.LowConfidence ? LocalizationManager.T("Fuel_OcrLowConfidence") : null;
            }
            else
            {
                var reading = PumpDisplayParser.Parse(await ReadAsync(r.OcrJpeg), _settings.Current.FuelTolerance, SelectedFuelType.Value);
                Rate.SetFromOcr(reading.Rate, minConf);
                Quantity.SetFromOcr(reading.Quantity, minConf);
                Amount.SetFromOcr(reading.Amount, minConf);
                OcrNotice = !OcrEnabled ? LocalizationManager.T("Fuel_OcrUnavailable")
                    : reading.Rate == null && reading.Quantity == null && reading.Amount == null ? LocalizationManager.T("Fuel_OcrNothing")
                    : Rate.LowConfidence || Quantity.LowConfidence || Amount.LowConfidence ? LocalizationManager.T("Fuel_OcrLowConfidence") : null;
            }
            Revalidate();
            var anyRead = Rate.HasDetected || Quantity.HasDetected || Amount.HasDetected;
            var lowConf = Rate.LowConfidence || Quantity.LowConfidence || Amount.LowConfidence;
            if (!await ShouldRetakeAsync(anyRead, lowConf, inconsistent: ConsistencyWarning)) return;
        }
    });

    // ------------------------------------------------------------------ step 4: receipt

    [RelayCommand]
    private Task CaptureReceiptAsync() => RunAsync(async () =>
    {
        var r = await _capture.CaptureAsync(new CaptureRequest(CaptureMode.Document, EvidenceKind.FuelReceiptPhoto, "Fuel_CaptureReceipt"));
        if (r == null) return;
        _draft.ReceiptPhoto = r;
        ReceiptPhoto = r.Jpeg;

        // Accurate path: the server vision model reads the bill. It also returns rate/quantity/amount, which drive the
        // receipt auto-correct in ApplyServerReceipt (the printed bill is the authoritative record).
        var server = await ReadServerAsync(ServerOcrKind.Receipt, r.Jpeg);
        if (server != null)
        {
            _lastServerReceipt = server;
            _lastReceiptReading = null;
            ApplyServerReceipt(server);
            return;
        }

        _lastServerReceipt = null;
        _lastReceiptReading = ReceiptParser.Parse(await ReadAsync(r.Jpeg), DateTime.Today);
        ApplyReceipt(_lastReceiptReading);
    });

    private ReceiptReading? _lastReceiptReading;
    private ServerOcrResponse? _lastServerReceipt;

    /// <summary>
    /// Apply the receipt OCR to the fields according to the receipt type:
    /// <list type="bullet">
    /// <item><b>Computer-generated / printed</b>: OCR pre-fills bill number, date and station (a low-confidence read
    /// still asks the employee to confirm), and the receipt amount is cross-checked against the pump amount.</item>
    /// <item><b>Hand-written</b>: OCR is not trusted (even the server model guesses on messy handwriting), so nothing
    /// is pre-filled — the employee types the bill details and the photo stands as evidence. The server still reads
    /// and cross-checks the photo independently.</item>
    /// </list>
    /// </summary>
    private void ApplyReceipt(ReceiptReading reading)
    {
        if (ReceiptHandwritten)
        {
            BillNumber.Clear();
            OcrNotice = LocalizationManager.T("Fuel_ReceiptHandwrittenHint");
            return;
        }
        BillNumber.SetFromOcr(reading.BillNumber, _settings.Current.MinOcrConfidence);
        if (reading.BillDate is DateTime d) BillDate = d;
        if (!string.IsNullOrWhiteSpace(reading.StationName) && string.IsNullOrWhiteSpace(StationName)) StationName = reading.StationName;
        if (reading.Amount != null && FuelService.Dec(reading.Amount.Value) is var receiptAmount && receiptAmount > 0
            && FuelService.Dec(Amount.Value) is var pumpAmount && pumpAmount > 0 && Math.Abs(receiptAmount - pumpAmount) > _settings.Current.FuelTolerance)
            OcrNotice = LocalizationManager.F("Fuel_Inconsistent", (receiptAmount - pumpAmount).ToString("0.00", CultureInfo.InvariantCulture));
        else
            OcrNotice = !OcrEnabled ? LocalizationManager.T("Fuel_OcrUnavailable")
                : BillNumber.LowConfidence ? LocalizationManager.T("Fuel_OcrLowConfidence") : null;
    }

    /// <summary>
    /// Apply the SERVER receipt OCR. Same rules as <see cref="ApplyReceipt"/> for bill number / date / station, plus the
    /// receipt auto-correct (#2): when the printed receipt's rate × quantity ≈ amount (self-consistent), those values are
    /// preferred over the pump-step reading — this fixes a pump misread (e.g. a label read as the quantity) automatically.
    /// Not applied to a hand-written receipt (handwriting is not trusted).
    /// </summary>
    private void ApplyServerReceipt(ServerOcrResponse s)
    {
        var minConf = _settings.Current.MinOcrConfidence;
        if (ReceiptHandwritten)
        {
            BillNumber.Clear();
            OcrNotice = LocalizationManager.T("Fuel_ReceiptHandwrittenHint");
            return;
        }
        BillNumber.SetFromOcr(TextCand(s.BillNumber, s.Confidence), minConf, OcrSource.Server);
        if (ReceiptDate(s.BillDate) is DateTime d) BillDate = d;
        if (!string.IsNullOrWhiteSpace(s.StationName) && string.IsNullOrWhiteSpace(StationName)) StationName = s.StationName!.Trim();

        var applied = false;
        if (s.Rate is { } rr && rr > 0 && s.Quantity is { } qq && qq > 0 && s.Amount is { } aa && aa > 0
            && FuelMath.IsConsistent(rr, qq, aa, _settings.Current.FuelTolerance, out _))
        {
            Rate.SetFromOcr(NumCand(s.Rate, s.Confidence), minConf, OcrSource.Server);
            Quantity.SetFromOcr(NumCand(s.Quantity, s.Confidence), minConf, OcrSource.Server);
            Amount.SetFromOcr(NumCand(s.Amount, s.Confidence), minConf, OcrSource.Server);
            applied = true;
        }

        if (applied)
            OcrNotice = LocalizationManager.T("Fuel_ReceiptApplied");
        else if (s.Amount is { } ra && ra > 0 && FuelService.Dec(Amount.Value) is var pa && pa > 0 && Math.Abs(ra - pa) > _settings.Current.FuelTolerance)
            OcrNotice = LocalizationManager.F("Fuel_Inconsistent", (ra - pa).ToString("0.00", CultureInfo.InvariantCulture));
        else
            OcrNotice = BillNumber.LowConfidence ? LocalizationManager.T("Fuel_OcrLowConfidence") : null;
        Revalidate();
    }

    /// <summary>Parses the server's bill date (yyyy-MM-dd, read tolerantly) within a year of today; null otherwise.</summary>
    private static DateTime? ReceiptDate(string? text) =>
        DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && Math.Abs((d.Date - DateTime.Today).TotalDays) <= 400
            ? d.Date : null;

    partial void OnReceiptHandwrittenChanged(bool value)
    {
        if (_lastServerReceipt != null) ApplyServerReceipt(_lastServerReceipt);
        else if (_lastReceiptReading != null) ApplyReceipt(_lastReceiptReading);
        else if (value) OcrNotice = LocalizationManager.T("Fuel_ReceiptHandwrittenHint");
    }

    // ------------------------------------------------------------------ step 5: selfie (auto capture)

    [RelayCommand]
    private Task CaptureSelfieAsync() => RunAsync(async () =>
    {
        var liveness = _settings.Current.GetBool(SettingKeys.EnableLivenessCheck);
        var r = await _capture.CaptureAsync(new CaptureRequest(CaptureMode.AutoSelfie, EvidenceKind.FuelSelfie, "Fuel_Step5", "Fuel_SelfieAuto", liveness));
        if (r == null) return;
        _draft.Selfie = r;
        SelfiePhoto = r.Jpeg;
        SelfieNote = r.ManualCapture ? LocalizationManager.T("Fuel_SelfieManualNote") : LocalizationManager.T("Fuel_SelfieDone");
    });

    // ------------------------------------------------------------------ validation & navigation

    private void Revalidate()
    {
        // Plate
        if (!string.IsNullOrWhiteSpace(Plate.Value))
        {
            var (norm, valid, id) = PlateParser.Validate(Plate.Value, _vehicleIndex);
            _vehicleId = id;
            var vehicle = id.HasValue ? _vehicles.FirstOrDefault(v => v.VehicleId == id) : null;
            VehicleWarning = !valid || id == null;
            VehicleMessage = !valid ? LocalizationManager.T("Fuel_PlateInvalid")
                : vehicle != null ? LocalizationManager.F("Fuel_VehicleKnown", $"{vehicle.RegistrationNumber} {vehicle.MakeModel}".Trim())
                : LocalizationManager.T("Fuel_VehicleUnknown");
            if (vehicle != null && _draft.VehicleId != vehicle.VehicleId)
            {
                _draft.VehicleId = vehicle.VehicleId;
                SetVehicleFuelOptions(vehicle);
                _lastOdometer = vehicle.LastOdometerKm;
                _ = RefreshLastOdometerAsync(vehicle.VehicleId);
            }
            _ = norm;
        }
        else
        {
            VehicleMessage = null;
        }

        // Odometer
        var odoDigits = OdometerParser.DigitsOnly(Odometer.Value);
        if (long.TryParse(odoDigits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var km))
        {
            var check = OdometerParser.Check(km, _lastOdometer, _settings.Current.GetInt(SettingKeys.FuelMaxDailyKm, 1, 10_000) * 7);
            _odometerRollback = check.Warning == OdoWarn.Rollback;
            OdometerWarning = check.Warning is OdoWarn.Rollback or OdoWarn.LargeJump;
            OdometerMessage = check.Warning switch
            {
                OdoWarn.Rollback => LocalizationManager.F("Fuel_OdometerRollback", _lastOdometer),
                OdoWarn.LargeJump => LocalizationManager.F("Fuel_OdometerJump", check.DistanceKm),
                _ => _lastOdometer.HasValue ? LocalizationManager.F("Fuel_LastOdometer", _lastOdometer) : null
            };
        }
        else
        {
            _odometerRollback = false;
            OdometerWarning = false;
            OdometerMessage = _lastOdometer.HasValue ? LocalizationManager.F("Fuel_LastOdometer", _lastOdometer) : null;
        }

        // Rate × quantity ≈ amount
        var rate = FuelService.Dec(Rate.Value);
        var qty = FuelService.Dec(Quantity.Value);
        var amt = FuelService.Dec(Amount.Value);
        if (rate > 0 && qty > 0 && amt > 0)
        {
            var ok = FuelMath.IsConsistent(rate, qty, amt, _settings.Current.FuelTolerance, out var diff);
            ConsistencyWarning = !ok;
            ConsistencyMessage = ok ? LocalizationManager.T("Fuel_Consistent") : LocalizationManager.F("Fuel_Inconsistent", diff.ToString("0.00", CultureInfo.InvariantCulture));
        }
        else
        {
            ConsistencyMessage = null;
            ConsistencyWarning = false;
        }
    }

    private async Task RefreshLastOdometerAsync(int vehicleId)
    {
        var last = await _refresh.GetLastOdometerAsync(vehicleId, CancellationToken.None);
        if (last != _lastOdometer)
        {
            _lastOdometer = last;
            MainThread.BeginInvokeOnMainThread(Revalidate);
        }
    }

    /// <summary>
    /// Restrict the fuel-type choices to the matched vehicle's allowed set (bi-fuel = Petrol+CNG; legacy rows with no
    /// set fall back to the single primary type). Auto-selects when there is only one; otherwise pre-selects the primary.
    /// </summary>
    private void SetVehicleFuelOptions(LocalVehicle vehicle)
    {
        var allowed = vehicle.AllowedFuelTypes != 0 ? (FuelTypeSet)vehicle.AllowedFuelTypes : FuelMath.BitFor(vehicle.FuelType);
        var types = new[] { FuelType.Petrol, FuelType.Diesel, FuelType.CNG }.Where(t => allowed.HasFlag(FuelMath.BitFor(t))).ToList();
        if (types.Count == 0) types.Add(vehicle.FuelType);   // safety: never leave the picker empty
        FuelTypes.Clear();
        foreach (var t in types) FuelTypes.Add(new Option<FuelType>(t, LocalizationManager.T("FuelType_" + t)));
        var primary = types.Contains(vehicle.FuelType) ? vehicle.FuelType : types[0];
        SelectedFuelType = FuelTypes.First(f => f.Value == primary);
    }

    private string? ValidateStep(int step)
    {
        static bool Missing(OcrField f) => string.IsNullOrWhiteSpace(f.Value);
        switch (step)
        {
            case 1:
                if (_draft.PlatePhoto == null) return LocalizationManager.T("Fuel_PhotoRequired");
                if (Missing(Plate)) return LocalizationManager.T("Fuel_ValueRequired");
                Plate.Value = VehicleNumber.Normalize(Plate.Value);
                if (Plate.MissingReason) return LocalizationManager.T("Fuel_ReasonRequired");
                return null;
            case 2:
                if (_draft.PumpPhoto == null) return LocalizationManager.T("Fuel_PhotoRequired");
                if (Missing(Rate) || Missing(Quantity) || Missing(Amount)) return LocalizationManager.T("Fuel_ValueRequired");
                if (FuelService.Dec(Rate.Value) <= 0 || FuelService.Dec(Quantity.Value) <= 0 || FuelService.Dec(Amount.Value) <= 0)
                    return LocalizationManager.T("Fuel_ValueRequired");
                if (Rate.MissingReason || Quantity.MissingReason || Amount.MissingReason) return LocalizationManager.T("Fuel_ReasonRequired");
                return null;
            case 3:
                if (_draft.OdometerPhoto == null) return LocalizationManager.T("Fuel_PhotoRequired");
                Odometer.Value = OdometerParser.DigitsOnly(Odometer.Value);
                if (Missing(Odometer)) return LocalizationManager.T("Fuel_ValueRequired");
                if (Odometer.MissingReason) return LocalizationManager.T("Fuel_ReasonRequired");
                return null;
            case 4:
                if (ReceiptDeferred && DeferAllowed) return null;
                if (_draft.ReceiptPhoto == null) return LocalizationManager.T("Fuel_PhotoRequired");
                if (BillNumber.MissingReason) return LocalizationManager.T("Fuel_ReasonRequired");
                return null;
            case 5:
                if (SelfieRequired && _draft.Selfie == null) return LocalizationManager.T("Att_SelfieRequired");
                return null;
            default:
                return null;
        }
    }

    [RelayCommand]
    private async Task NextAsync()
    {
        var error = ValidateStep(Step);
        if (error != null)
        {
            ErrorMessage = error;
            return;
        }
        // A lower or implausibly high odometer is allowed (the server flags the risk) but must be a conscious choice.
        if (Step == 3 && OdometerWarning && !await Dialogs.ConfirmAsync($"{OdometerMessage}\n\n{LocalizationManager.T("Fuel_OdometerConfirm")}"))
            return;
        // Rate × quantity not matching the amount is the strongest sign of a bad OCR read or a typo (e.g. a dropped
        // decimal). Make the employee reconcile it before leaving the pump step, showing the computed vs entered amount.
        if (Step == 2 && ConsistencyWarning)
        {
            var computed = Math.Round(FuelService.Dec(Rate.Value) * FuelService.Dec(Quantity.Value), 2);
            var entered = FuelService.Dec(Amount.Value);
            var msg = LocalizationManager.F("Fuel_ConsistencyConfirm",
                computed.ToString("0.00", CultureInfo.InvariantCulture), entered.ToString("0.00", CultureInfo.InvariantCulture));
            if (!await Dialogs.ConfirmAsync(msg)) return;
        }
        ErrorMessage = null;
        if (Step < StepCount) { Step++; ResetStepNotice(); }
        if (Step == 5 && _draft.Selfie == null && SelfieRequired) await CaptureSelfieAsync(); // open auto-capture immediately
    }

    [RelayCommand]
    private void Back()
    {
        if (Step > 1) { Step--; ResetStepNotice(); }
    }

    /// <summary>True when leaving now would throw away photos or values the employee already captured.</summary>
    public bool HasUnsavedData => _draft.PlatePhoto != null || _draft.OdometerPhoto != null || _draft.PumpPhoto != null
        || _draft.ReceiptPhoto != null || _draft.Selfie != null || !string.IsNullOrWhiteSpace(Plate.Value) || !string.IsNullOrWhiteSpace(Odometer.Value);

    /// <summary>Back/up from the wizard: one step back, or (at step 1) leave — asking first if something was captured.</summary>
    public async Task GoBackOrLeaveAsync()
    {
        if (CanGoBack) { Back(); return; }
        if (!HasUnsavedData || await Dialogs.ConfirmAsync(LocalizationManager.T("Fuel_DiscardConfirm")))
            await Shell.Current.GoToAsync("..");
    }

    /// <summary>An OCR notice belongs to the photo of one step; only "OCR unavailable" stays across steps.</summary>
    private void ResetStepNotice()
    {
        ErrorMessage = null;
        OcrNotice = OcrEnabled ? null : LocalizationManager.T("Fuel_OcrUnavailable");
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        if (await Dialogs.ConfirmAsync(LocalizationManager.T("Fuel_CancelConfirm"))) await Shell.Current.GoToAsync("..");
    }

    private void BuildSummary()
    {
        var lines = new List<string>
        {
            $"{LocalizationManager.T("Fuel_VehicleNumber")}: {Plate.Value}{Corrected(Plate)}",
            $"{LocalizationManager.T("Fuel_OdometerKm")}: {Odometer.Value}{Corrected(Odometer)}",
            $"{LocalizationManager.T("Fuel_FuelType")}: {SelectedFuelType.Name}",
            $"{LocalizationManager.T("Fuel_Rate")}: {Rate.Value}{Corrected(Rate)}",
            $"{LocalizationManager.T("Fuel_Quantity")}: {Quantity.Value} {UnitText}{Corrected(Quantity)}",
            $"{LocalizationManager.T("Fuel_Amount")}: {Amount.Value}{Corrected(Amount)}",
            ReceiptDeferred ? LocalizationManager.T("Fuel_ReceiptPending")
                : $"{LocalizationManager.T("Fuel_BillNumber")}: {BillNumber.Value}{Corrected(BillNumber)} • {BillDate:dd MMM yyyy}",
            $"{LocalizationManager.T("Gps_Title")}: {Location.StatusText}"
        };
        if (!string.IsNullOrWhiteSpace(StationName)) lines.Insert(lines.Count - 1, $"{LocalizationManager.T("Fuel_Station")}: {StationName.Trim()}");
        if (ConsistencyWarning) lines.Add("⚠ " + ConsistencyMessage);
        if (OdometerWarning) lines.Add("⚠ " + OdometerMessage);
        if (VehicleWarning) lines.Add("⚠ " + VehicleMessage);
        if (_draft.Selfie?.ManualCapture == true) lines.Add("• " + LocalizationManager.T("Fuel_SelfieManualNote"));
        Summary = string.Join("\n", lines);
    }

    private static string Corrected(OcrField f) => f.HasDetected && f.ToOcrValue().WasCorrected ? $" ({LocalizationManager.T("Fuel_Corrected")})" : "";

    [RelayCommand]
    private Task SubmitAsync() => RunAsync(async () =>
    {
        for (var s = 1; s <= 5; s++)
        {
            var err = ValidateStep(s);
            if (err != null) { Step = s; ErrorMessage = err; return; }
        }
        var ctx = await Location.EnsureFreshAsync(TimeSpan.FromMinutes(3));
        if (ctx == null) return;
        if (ctx.Blocked) { await Dialogs.AlertAsync(ctx.BlockMessage!); return; }
        _draft.Context = ctx;
        _draft.VehicleId = _vehicleId;
        _draft.VehicleNumber = Plate.ToOcrValue();
        _draft.Odometer = Odometer.ToOcrValue();
        _draft.FuelType = SelectedFuelType.Value;
        _draft.Rate = Rate.ToOcrValue();
        _draft.Quantity = Quantity.ToOcrValue();
        _draft.Amount = Amount.ToOcrValue();
        _draft.ReceiptDeferred = ReceiptDeferred && DeferAllowed;
        _draft.BillNumber = _draft.ReceiptDeferred || string.IsNullOrWhiteSpace(BillNumber.Value) ? null : BillNumber.ToOcrValue();
        _draft.BillDateLocal = _draft.ReceiptDeferred ? null : BillDate.Date;
        _draft.FuelStationName = StationName;
        await _fuel.SubmitAsync(_draft);
        _ = _voice.SpeakKeyAsync("Voice_Saved");
        await Dialogs.AlertAsync(LocalizationManager.T("Fuel_Saved"));
        _draft = new FuelDraft();
        await Shell.Current.GoToAsync("..");
    }, showAlert: true);
}
