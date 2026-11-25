using Orient.Contracts;
using Orient.Domain;

namespace Orient.Mobile.Services;

public sealed record FieldContext(GeoFix? Fix, DeviceSignals Signals, bool Blocked, string? BlockMessage, bool AccuracyPoor)
{
    public bool HasFix => Fix != null;
}

/// <summary>
/// Collects the location fix and device signals for a business action and applies the mock-location policy:
/// BlockMockLocation=true → the action is blocked with a clear message and a MockLocationDetected event is recorded;
/// otherwise the transaction is only flagged (GeoFix.IsMock travels to the server).
/// </summary>
public sealed class FieldContextService
{
    private readonly ILocationService _location;
    private readonly IDeviceSignalsService _signals;
    private readonly SettingsService _settings;
    private readonly TrackingRecorder _recorder;
    private readonly AppState _state;

    public FieldContextService(ILocationService location, IDeviceSignalsService signals, SettingsService settings, TrackingRecorder recorder, AppState state)
    {
        _location = location;
        _signals = signals;
        _settings = settings;
        _recorder = recorder;
        _state = state;
    }

    public async Task<FieldContext> CaptureAsync(CancellationToken ct, TimeSpan? timeout = null)
    {
        var settings = await _settings.GetAsync();
        var signals = _signals.Collect();
        GeoFix? fix = null;
        if (_location.IsLocationEnabled())
            fix = await _location.GetCurrentFixAsync(timeout ?? TimeSpan.FromSeconds(25), ct);

        if (fix == null)
            await _recorder.RecordDiagnosticAsync(_location.IsLocationEnabled() ? TrackingEventType.GpsUnavailable : TrackingEventType.LocationServicesOff, _state.ActiveDutySessionId);

        var mock = fix?.IsMock == true || signals.MockLocationAppDetected;
        if (fix?.IsMock == true)
            await _recorder.RecordDiagnosticAsync(TrackingEventType.MockLocationDetected, _state.ActiveDutySessionId);
        if (fix?.IsMock == true && settings.GetBool(SettingKeys.BlockMockLocation))
            return new FieldContext(fix, signals, true, LocalizationManager.T("Err_MockLocationBlocked"), false);
        if (signals.RootIndicators && settings.GetBool(SettingKeys.BlockRootedDevices))
            return new FieldContext(fix, signals, true, LocalizationManager.T("Err_RootedBlocked"), false);

        var minAcc = settings.GetInt(SettingKeys.MinimumGPSAccuracyMeters, 5, 5000);
        var poor = fix?.AccuracyMeters is double acc && acc > minAcc;
        _ = mock;
        return new FieldContext(fix, signals, false, null, poor);
    }
}
