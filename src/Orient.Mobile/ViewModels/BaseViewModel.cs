using CommunityToolkit.Mvvm.ComponentModel;
using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Core;
using Orient.Mobile.Core.Ocr;
using Orient.Mobile.Services;
using Orient.Mobile.Services.Api;

namespace Orient.Mobile.ViewModels;

public abstract partial class BaseViewModel : ObservableObject
{
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string? _infoMessage;

    public LocalizationManager L => LocalizationManager.Instance;

    /// <summary>Menu key (Orient.Domain.MenuKeys) whose permission guards this page; null = not guarded.</summary>
    public virtual string? MenuKey => null;

    public virtual Task OnAppearingAsync() => Task.CompletedTask;
    public virtual void OnDisappearing() { }

    /// <summary>Runs an action with busy state and user-friendly error reporting (never crashes the UI).</summary>
    protected async Task RunAsync(Func<Task> action, bool showAlert = false)
    {
        if (IsBusy) return;
        IsBusy = true;
        ErrorMessage = null;
        try
        {
            await action();
        }
        catch (ApiException ex)
        {
            ErrorMessage = ex.IsTransient ? LocalizationManager.T("Err_Network") : ex.Message;
            if (showAlert) await Dialogs.AlertAsync(ErrorMessage);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ErrorMessage = LocalizationManager.F("Err_SaveFailed", ex.Message);
            if (showAlert) await Dialogs.AlertAsync(ErrorMessage);
        }
        finally
        {
            IsBusy = false;
        }
    }

    protected static string Local(DateTime utc, string format = "dd MMM yyyy HH:mm") =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime().ToString(format, LocalizationManager.Instance.Culture);
}

/// <summary>Reusable "location status" panel: acquires a real fix and shows accuracy / mock / unavailable state.</summary>
public sealed partial class LocationPanel : ObservableObject
{
    private readonly FieldContextService _field;

    public LocationPanel(FieldContextService field) => _field = field;

    [ObservableProperty] private bool _isAcquiring;
    [ObservableProperty] private FieldContext? _context;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string? _warningText;
    [ObservableProperty] private bool _hasFix;
    [ObservableProperty] private bool _isBlocked;

    public DateTime? CapturedUtc { get; private set; }

    public async Task<FieldContext?> AcquireAsync(CancellationToken ct = default)
    {
        IsAcquiring = true;
        StatusText = LocalizationManager.T("Gps_Acquiring");
        WarningText = null;
        try
        {
            var ctx = await _field.CaptureAsync(ct);
            Context = ctx;
            CapturedUtc = DateTime.UtcNow;
            HasFix = ctx.HasFix;
            IsBlocked = ctx.Blocked;
            if (ctx.Fix is { } f)
            {
                StatusText = $"{f.Latitude:0.00000}, {f.Longitude:0.00000}   " +
                             (f.AccuracyMeters is double acc ? LocalizationManager.F("Gps_Accuracy", acc) : "");
                WarningText = ctx.Blocked ? ctx.BlockMessage
                    : f.IsMock ? LocalizationManager.T("Gps_Mock")
                    : ctx.AccuracyPoor ? LocalizationManager.T("Gps_Poor") : null;
            }
            else
            {
                StatusText = LocalizationManager.T("Track_GpsUnavailable");
                WarningText = ctx.Blocked ? ctx.BlockMessage : LocalizationManager.T("Gps_Unavailable");
            }
            return ctx;
        }
        finally
        {
            IsAcquiring = false;
        }
    }

    /// <summary>Re-acquire if the last fix is older than maxAge (used right before saving).</summary>
    public async Task<FieldContext?> EnsureFreshAsync(TimeSpan maxAge)
    {
        if (Context != null && CapturedUtc.HasValue && DateTime.UtcNow - CapturedUtc.Value < maxAge) return Context;
        return await AcquireAsync();
    }
}

/// <summary>
/// One OCR-able value in the fuel wizard: what OCR read, what the employee submits and why it changed.
/// Converts to the Contracts <see cref="OcrValue"/>.
/// </summary>
public sealed partial class OcrField : ObservableObject
{
    private readonly Func<bool> _requireReason;
    private readonly Func<bool> _allowManualCorrection;

    public OcrField(Func<bool> requireReason, Func<bool> allowManualCorrection)
    {
        _requireReason = requireReason;
        _allowManualCorrection = allowManualCorrection;
    }

    [ObservableProperty] private string? _detected;
    [ObservableProperty] private string? _detectedRaw;
    [ObservableProperty] private double? _confidence;
    [ObservableProperty] private string _value = "";
    [ObservableProperty] private string? _reason;

    public bool HasDetected => !string.IsNullOrWhiteSpace(Detected);
    public string DetectedLabel => HasDetected ? LocalizationManager.F("Fuel_OcrRead", Detected) : "";
    public bool IsEditable => !HasDetected || _allowManualCorrection();
    public bool ShowReason => OcrValueBuilder.NeedsReason(Detected, Value, null, _requireReason()) || (HasDetected && !string.IsNullOrEmpty(Reason));
    public bool MissingReason => OcrValueBuilder.NeedsReason(Detected, Value, Reason, _requireReason());

    partial void OnDetectedChanged(string? value)
    {
        OnPropertyChanged(nameof(HasDetected));
        OnPropertyChanged(nameof(DetectedLabel));
        OnPropertyChanged(nameof(IsEditable));
        OnPropertyChanged(nameof(ShowReason));
    }

    partial void OnValueChanged(string value) => OnPropertyChanged(nameof(ShowReason));

    /// <summary>True when OCR read something but its confidence was below the threshold — shows a "please double-check" notice.</summary>
    public bool LowConfidence { get; private set; }

    /// <summary>Where the current pre-fill came from: on-device ML Kit (Device) or the server vision model (Server).</summary>
    private OcrSource _detectedSource = OcrSource.Device;

    /// <param name="minConfidence">MinimumOCRConfidence; a known confidence below it flags <see cref="LowConfidence"/> (a soft
    /// "please check" notice) but the read is STILL pre-filled, so a correct read never has to be re-typed.</param>
    /// <param name="source">Device = on-device ML Kit; Server = the server vision model (accurate online pre-fill).</param>
    public void SetFromOcr(OcrCandidate? candidate, double? minConfidence = null, OcrSource source = OcrSource.Device)
    {
        Detected = candidate?.Value;
        DetectedRaw = candidate?.DetectedText;
        Confidence = candidate?.Confidence;
        Reason = null;
        _detectedSource = candidate != null ? source : OcrSource.Device;
        LowConfidence = candidate != null && !OcrValueBuilder.ShouldPrefill(candidate.Confidence, minConfidence);
        Value = candidate?.Value ?? ""; // always pre-fill; low confidence only shows a notice, it does not blank the field
        OnPropertyChanged(nameof(LowConfidence));
    }

    public void Clear()
    {
        Detected = null;
        DetectedRaw = null;
        Confidence = null;
        Reason = null;
        Value = "";
        LowConfidence = false;
        _detectedSource = OcrSource.Device;
        OnPropertyChanged(nameof(LowConfidence));
    }

    public OcrValue ToOcrValue() => OcrValueBuilder.Build(DetectedRaw, Detected, Confidence, Value, Reason, _detectedSource);
}

/// <summary>Picker item with a localised display name.</summary>
public sealed record Option<T>(T Value, string Name)
{
    public override string ToString() => Name;
}
