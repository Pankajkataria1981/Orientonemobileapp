using Microsoft.Extensions.Logging;
using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Core;
using Orient.Mobile.Data;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services.Sync;

namespace Orient.Mobile.Services;

/// <summary>
/// Writes tracking rows (location fixes and diagnostic events) to the encrypted DB. Used by the Android foreground
/// service and by business actions. Coordinates are only ever written from a real fix.
/// </summary>
public sealed class TrackingRecorder
{
    private readonly LocalDatabase _db;
    private readonly SettingsService _settings;
    private readonly IDeviceSignalsService _signals;
    private readonly AppState _state;
    private readonly IServiceProvider _services;
    private readonly ILogger<TrackingRecorder> _log;

    public TrackingRecorder(LocalDatabase db, SettingsService settings, IDeviceSignalsService signals, AppState state,
        IServiceProvider services, ILogger<TrackingRecorder> log)
    {
        _db = db;
        _settings = settings;
        _signals = signals;
        _state = state;
        _services = services;
        _log = log;
    }

    public async Task RecordFixAsync(GeoFix fix, Guid? dutySessionId)
    {
        var settings = await _settings.GetAsync();
        var (battery, charging) = _signals.GetBattery();
        var now = DateTime.UtcNow;
        var conn = await _db.GetAsync();
        await conn.InsertAsync(new LocalGpsPoint
        {
            GpsEventId = Guid.NewGuid(),
            DutySessionId = dutySessionId,
            EventType = TrackingEventType.Location,
            Latitude = fix.Latitude,
            Longitude = fix.Longitude,
            AccuracyMeters = fix.AccuracyMeters,
            SpeedMps = fix.SpeedMps,
            HeadingDegrees = fix.HeadingDegrees,
            AltitudeMeters = fix.AltitudeMeters,
            DeviceCaptureTimeUtc = now,
            FixTimeUtc = fix.FixTimeUtc,
            BatteryPercent = battery,
            IsCharging = charging,
            Provider = fix.Provider,
            MockLocationSignal = fix.IsMock,
            TrackingSettingsVersion = settings.Version
        });
        if (fix.IsMock) await RecordDiagnosticAsync(TrackingEventType.MockLocationDetected, dutySessionId);
        if (battery is < 15 && charging != true) await RecordLowBatteryOnceAsync(dutySessionId, battery.Value);
        if (dutySessionId.HasValue)
        {
            var duty = await conn.FindAsync<LocalDutySession>(dutySessionId.Value);
            if (duty != null)
            {
                duty.LastFixUtc = now;
                await conn.UpdateAsync(duty);
            }
        }
        MainThread.BeginInvokeOnMainThread(() => _state.LastFixUtc = now);
    }

    public async Task RecordDiagnosticAsync(TrackingEventType type, Guid? dutySessionId)
    {
        var settings = await _settings.GetAsync();
        var (battery, charging) = _signals.GetBattery();
        var conn = await _db.GetAsync();
        await conn.InsertAsync(new LocalGpsPoint
        {
            GpsEventId = Guid.NewGuid(),
            DutySessionId = dutySessionId,
            EventType = type,
            DeviceCaptureTimeUtc = DateTime.UtcNow,
            BatteryPercent = battery,
            IsCharging = charging,
            MockLocationSignal = type == TrackingEventType.MockLocationDetected,
            TrackingSettingsVersion = settings.Version
        });
        _log.LogInformation("Tracking diagnostic {Type}", type);
    }

    private DateTime _lastLowBattery = DateTime.MinValue;

    private async Task RecordLowBatteryOnceAsync(Guid? dutySessionId, int battery)
    {
        if (DateTime.UtcNow - _lastLowBattery < TimeSpan.FromHours(1)) return;
        _lastLowBattery = DateTime.UtcNow;
        await RecordDiagnosticAsync(TrackingEventType.LowBattery, dutySessionId);
    }

    /// <summary>Asks the sync engine to push GPS if online (non-blocking for the caller's tick).</summary>
    public void RequestUpload()
    {
        var sync = _services.GetService<SyncEngine>();
        if (sync != null) _ = sync.TriggerGpsUploadAsync(CancellationToken.None);
    }

    /// <summary>True when the active duty's window has expired (caller then auto-ends duty).</summary>
    public async Task<bool> DutyWindowExpiredAsync(Guid dutySessionId)
    {
        var settings = await _settings.GetAsync();
        if (!settings.GetBool(SettingKeys.AutoEndDutyAtWindowEnd)) return false;
        var conn = await _db.GetAsync();
        var duty = await conn.FindAsync<LocalDutySession>(dutySessionId);
        if (duty == null || duty.Status != DutyStatus.Active) return false;
        var window = DutyWindow.Parse(settings.GetString(SettingKeys.TrackingDutyStartLocal), settings.GetString(SettingKeys.TrackingDutyEndLocal));
        var tz = TimeZoneHelper.Resolve(settings.GetString(SettingKeys.TimeZoneId));
        var startedLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(duty.StartUtc, DateTimeKind.Utc), tz);
        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz);
        return window.HasExpired(startedLocal, nowLocal);
    }
}

public static class TimeZoneHelper
{
    /// <summary>Resolves Windows ("India Standard Time") or IANA ("Asia/Kolkata") ids; falls back to the device zone.</summary>
    public static TimeZoneInfo Resolve(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return TimeZoneInfo.Local;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana))
            {
                try { return TimeZoneInfo.FindSystemTimeZoneById(iana); } catch (TimeZoneNotFoundException) { }
            }
            return TimeZoneInfo.Local;
        }
    }

    public static DateTime ToLocal(DateTime utc, string? tzId) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Resolve(tzId));
}
