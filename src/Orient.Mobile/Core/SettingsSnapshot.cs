using System.Globalization;
using Orient.Domain;

namespace Orient.Mobile.Core;

/// <summary>
/// Documented defaults of every setting (mirrors the comments in Orient.Domain.SettingKeys).
/// Used when nothing has been downloaded yet; the server values always win once cached.
/// </summary>
public static class SettingsDefaults
{
    public static readonly IReadOnlyDictionary<string, string> Values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [SettingKeys.GPSUpdateIntervalSeconds] = "300",
        [SettingKeys.GPSUpdateIntervalOffDutySeconds] = "900",
        [SettingKeys.GPSTrackingEnabled] = "true",
        [SettingKeys.OffDutyTrackingEnabled] = "true",
        [SettingKeys.TrackingDutyStartLocal] = "08:00",
        [SettingKeys.TrackingDutyEndLocal] = "21:00",
        [SettingKeys.AutoEndDutyAtWindowEnd] = "true",
        [SettingKeys.MinimumGPSAccuracyMeters] = "50",
        [SettingKeys.StaleLocationFactor] = "2",
        [SettingKeys.OfflineAfterMinutes] = "60",
        [SettingKeys.AllowConcurrentDutySessions] = "false",
        [SettingKeys.GpsGapFactor] = "3",
        [SettingKeys.GeofenceRadiusMeters] = "200",
        [SettingKeys.BlockMockLocation] = "true",
        [SettingKeys.BlockRootedDevices] = "false",
        [SettingKeys.EnableFaceVerification] = "true",
        [SettingKeys.EnableLivenessCheck] = "true",
        [SettingKeys.LivenessMode] = "head",
        [SettingKeys.RequireAttendanceSelfie] = "true",
        [SettingKeys.RequireVisitSelfie] = "true",
        [SettingKeys.RequireFuelSelfie] = "true",
        [SettingKeys.EnableCaptureZoom] = "true",
        [SettingKeys.RequireDutyStartSelfie] = "false",
        [SettingKeys.PhotoCompressionQuality] = "80",
        [SettingKeys.PhotoMaxDimension] = "1600",
        [SettingKeys.EnableDeviceOCR] = "true",
        [SettingKeys.EnableServerOCR] = "true",
        [SettingKeys.MinimumOCRConfidence] = "0.70",
        [SettingKeys.EnableManualCorrection] = "true",
        [SettingKeys.RequireCorrectionReason] = "true",
        [SettingKeys.FuelCalculationTolerance] = "1.00",
        [SettingKeys.FuelAlertThreshold] = "60",
        [SettingKeys.FuelMinHoursBetweenRefills] = "12",
        [SettingKeys.FuelMaxDailyKm] = "600",
        [SettingKeys.FuelEfficiencyDeviationPct] = "35",
        [SettingKeys.FuelStationMaxDistanceMeters] = "500",
        [SettingKeys.AllowDelayedReceiptHours] = "48",
        [SettingKeys.VisitMinDurationMinutes] = "5",
        [SettingKeys.VisitMaxOpenHours] = "10",
        [SettingKeys.VisitLocationToleranceMeters] = "300",
        [SettingKeys.OfflineLoginExpiryHours] = "72",
        [SettingKeys.SyncRetryIntervalMinutes] = "15",
        [SettingKeys.MaximumOfflineStorageMB] = "1024",
        [SettingKeys.GpsBatchSize] = "200",
        [SettingKeys.MaxFailedLogins] = "5",
        [SettingKeys.LockoutMinutes] = "30",
        [SettingKeys.PasswordExpiryDays] = "0",
        [SettingKeys.PasswordMinLength] = "8",
        [SettingKeys.AccessTokenMinutes] = "30",
        [SettingKeys.RefreshTokenDays] = "30",
        [SettingKeys.SingleDeviceRestriction] = "true",
        [SettingKeys.MaxDevicesPerEmployee] = "1",
        [SettingKeys.AutoApproveFirstDevice] = "true",
        [SettingKeys.GPSDataRetentionDays] = "180",
        [SettingKeys.RouteHistoryRetentionDays] = "365",
        [SettingKeys.PhotoRetentionDays] = "400",
        [SettingKeys.TransactionRetentionDays] = "400",
        [SettingKeys.SupportedLanguages] = "en,hi,hi-Latn",
        [SettingKeys.EnableVoiceGuidance] = "true",
        [SettingKeys.TimeZoneId] = "India Standard Time",

        // Enterprise modules (ENTERPRISE_MODULES_DESIGN §7, mobile-visible keys)
        [SettingKeys.SalarySlipHistoryMonths] = "3",
        [SettingKeys.SalarySlipVerificationRequired] = "true",
        [SettingKeys.SalarySlipOfflineCacheEnabled] = "false",
        [SettingKeys.SalarySlipVerificationExpiryMinutes] = "10",
        [SettingKeys.SalarySlipDownloadEnabled] = "true",
        [SettingKeys.BroadcastEnabled] = "true",
        [SettingKeys.BroadcastDefaultPriority] = "1",
        [SettingKeys.BroadcastAcknowledgmentRequired] = "false",
        [SettingKeys.BroadcastAlertCategory] = "EMERGENCY",
        [SettingKeys.BroadcastAllowScheduling] = "true",
        [SettingKeys.PermissionCacheExpiryMinutes] = "15",
        [SettingKeys.OfflinePermissionValidityHours] = "72",
        [SettingKeys.DynamicMenuEnabled] = "true",
        [SettingKeys.RequirePermissionRefreshAtLogin] = "true",
        [SettingKeys.GPSIntegrityCheckEnabled] = "true",
        [SettingKeys.DetectMockLocation] = "true",
        [SettingKeys.DetectConnectivityLoss] = "true",
        [SettingKeys.LocationAccuracyThreshold] = "100",
        [SettingKeys.DeviceIntegrityCheckEnabled] = "true",
    };
}

/// <summary>Immutable typed view over effective settings: server values layered over documented defaults.</summary>
public sealed class SettingsSnapshot
{
    private readonly IReadOnlyDictionary<string, string> _values;

    public SettingsSnapshot(long version, IReadOnlyDictionary<string, string>? serverValues)
    {
        Version = version;
        var merged = new Dictionary<string, string>(SettingsDefaults.Values, StringComparer.OrdinalIgnoreCase);
        if (serverValues != null)
            foreach (var kv in serverValues) merged[kv.Key] = kv.Value;
        _values = merged;
    }

    public static SettingsSnapshot Defaults { get; } = new(0, null);

    /// <summary>0 = only defaults (nothing downloaded yet).</summary>
    public long Version { get; }

    public string GetString(string key) =>
        _values.TryGetValue(key, out var v) ? v : SettingsDefaults.Values.GetValueOrDefault(key, "");

    public int GetInt(string key, int min = int.MinValue, int max = int.MaxValue)
    {
        if (int.TryParse(GetString(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) return Math.Clamp(v, min, max);
        return int.TryParse(SettingsDefaults.Values.GetValueOrDefault(key, "0"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? Math.Clamp(d, min, max) : 0;
    }

    public bool GetBool(string key)
    {
        var s = GetString(key).Trim();
        if (bool.TryParse(s, out var b)) return b;
        if (s == "1") return true;
        if (s == "0") return false;
        return bool.TryParse(SettingsDefaults.Values.GetValueOrDefault(key, "false"), out var d) && d;
    }

    public decimal GetDecimal(string key)
    {
        if (decimal.TryParse(GetString(key), NumberStyles.Number, CultureInfo.InvariantCulture, out var v)) return v;
        return decimal.TryParse(SettingsDefaults.Values.GetValueOrDefault(key, "0"), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : 0m;
    }

    public double GetDouble(string key) => (double)GetDecimal(key);

    // Convenience accessors for the most used values (with safety clamps so a bad server value cannot break the app).
    public int GpsIntervalSeconds => GetInt(SettingKeys.GPSUpdateIntervalSeconds, 30, 3600);
    public int GpsIntervalOffDutySeconds => GetInt(SettingKeys.GPSUpdateIntervalOffDutySeconds, 60, 7200);
    public bool GpsTrackingEnabled => GetBool(SettingKeys.GPSTrackingEnabled);
    public bool OffDutyTrackingEnabled => GetBool(SettingKeys.OffDutyTrackingEnabled);
    public int GpsBatchSize => GetInt(SettingKeys.GpsBatchSize, 10, 1000);
    public int SyncRetryIntervalMinutes => GetInt(SettingKeys.SyncRetryIntervalMinutes, 1, 240);
    public int PhotoMaxDimension => GetInt(SettingKeys.PhotoMaxDimension, 480, 4096);
    public int PhotoCompressionQuality => GetInt(SettingKeys.PhotoCompressionQuality, 30, 100);
    public decimal FuelTolerance => GetDecimal(SettingKeys.FuelCalculationTolerance);
    public double MinOcrConfidence => GetDouble(SettingKeys.MinimumOCRConfidence);
    public LivenessMode LivenessMode => LivenessModeParser.Parse(GetString(SettingKeys.LivenessMode));
}
