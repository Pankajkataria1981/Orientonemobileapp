namespace Orient.Domain;

/// <summary>
/// Centrally managed setting keys (AppSettings.SettingKey). Values are stored as strings and typed on read.
/// Settings may be overridden per Department or per Employee (AppSettings.ScopeType/ScopeId).
/// Every change increments the global settings version (AppSettingsVersion) and is written to AppSettingsHistory.
/// </summary>
public static class SettingKeys
{
    // Tracking
    public const string GPSUpdateIntervalSeconds = "GPSUpdateIntervalSeconds";     // default 300 (on-duty fix interval)
    public const string GPSUpdateIntervalOffDutySeconds = "GPSUpdateIntervalOffDutySeconds"; // default 900 (off-duty safety interval)
    public const string GPSTrackingEnabled = "GPSTrackingEnabled";                 // true (master switch)
    public const string OffDutyTrackingEnabled = "OffDutyTrackingEnabled";         // true (track for safety even when not on duty)
    public const string TrackingDutyStartLocal = "TrackingDutyStartLocal";         // "08:00"
    public const string TrackingDutyEndLocal = "TrackingDutyEndLocal";             // "21:00"
    public const string AutoEndDutyAtWindowEnd = "AutoEndDutyAtWindowEnd";         // true
    public const string MinimumGPSAccuracyMeters = "MinimumGPSAccuracyMeters";     // 50
    public const string StaleLocationFactor = "StaleLocationFactor";               // 2 (x interval)
    public const string OfflineAfterMinutes = "OfflineAfterMinutes";               // 60
    public const string AllowConcurrentDutySessions = "AllowConcurrentDutySessions"; // false
    public const string GpsGapFactor = "GpsGapFactor";                             // 3 (x interval => gap, route line broken)

    // Geofence / location
    public const string GeofenceRadiusMeters = "GeofenceRadiusMeters";             // 200
    public const string BlockMockLocation = "BlockMockLocation";                   // true
    public const string BlockRootedDevices = "BlockRootedDevices";                 // false (flag only)

    // Evidence / face
    public const string EnableFaceVerification = "EnableFaceVerification";         // true
    public const string EnableLivenessCheck = "EnableLivenessCheck";               // true
    public const string LivenessMode = "LivenessMode";                             // head | blink | any
    public const string RequireAttendanceSelfie = "RequireAttendanceSelfie";       // true
    public const string RequireDutyStartSelfie = "RequireDutyStartSelfie";         // false
    public const string RequireVisitSelfie = "RequireVisitSelfie";                 // true
    public const string RequireFuelSelfie = "RequireFuelSelfie";                   // true
    public const string PhotoCompressionQuality = "PhotoCompressionQuality";       // 80
    public const string PhotoMaxDimension = "PhotoMaxDimension";                   // 1600
    public const string EnableCaptureZoom = "EnableCaptureZoom";                   // true (pinch / slider zoom while capturing)

    // OCR
    public const string EnableDeviceOCR = "EnableDeviceOCR";                       // true
    public const string EnableServerOCR = "EnableServerOCR";                       // true
    public const string MinimumOCRConfidence = "MinimumOCRConfidence";             // 0.70
    public const string EnableManualCorrection = "EnableManualCorrection";         // true
    public const string RequireCorrectionReason = "RequireCorrectionReason";       // true

    // Fuel
    public const string FuelCalculationTolerance = "FuelCalculationTolerance";     // 1.00 (INR)
    public const string FuelAlertThreshold = "FuelAlertThreshold";                 // 60 (risk score => alert)
    public const string FuelMinHoursBetweenRefills = "FuelMinHoursBetweenRefills"; // 12
    public const string FuelMaxDailyKm = "FuelMaxDailyKm";                         // 600
    public const string FuelEfficiencyDeviationPct = "FuelEfficiencyDeviationPct"; // 35
    public const string FuelStationMaxDistanceMeters = "FuelStationMaxDistanceMeters"; // 500
    public const string AllowDelayedReceiptHours = "AllowDelayedReceiptHours";     // 48

    // Visit
    public const string VisitMinDurationMinutes = "VisitMinDurationMinutes";       // 5
    public const string VisitMaxOpenHours = "VisitMaxOpenHours";                   // 10
    public const string VisitLocationToleranceMeters = "VisitLocationToleranceMeters"; // 300

    // Offline / sync
    public const string OfflineLoginExpiryHours = "OfflineLoginExpiryHours";       // 72
    public const string SyncRetryIntervalMinutes = "SyncRetryIntervalMinutes";     // 15
    public const string MaximumOfflineStorageMB = "MaximumOfflineStorageMB";       // 1024
    public const string GpsBatchSize = "GpsBatchSize";                             // 200

    // Security
    public const string MaxFailedLogins = "MaxFailedLogins";                       // 5
    public const string LockoutMinutes = "LockoutMinutes";                         // 30
    public const string PasswordExpiryDays = "PasswordExpiryDays";                 // 0 = never
    public const string PasswordMinLength = "PasswordMinLength";                   // 8
    public const string AccessTokenMinutes = "AccessTokenMinutes";                 // 30
    public const string RefreshTokenDays = "RefreshTokenDays";                     // 30
    public const string SingleDeviceRestriction = "SingleDeviceRestriction";       // true
    public const string MaxDevicesPerEmployee = "MaxDevicesPerEmployee";           // 1
    public const string AutoApproveFirstDevice = "AutoApproveFirstDevice";         // true

    // Retention
    public const string GPSDataRetentionDays = "GPSDataRetentionDays";             // 180
    public const string RouteHistoryRetentionDays = "RouteHistoryRetentionDays";   // 365
    public const string PhotoRetentionDays = "PhotoRetentionDays";                 // 400
    public const string TransactionRetentionDays = "TransactionRetentionDays";     // 400 (>= 365 mandatory)
    public const string PhotoOffloadEnabled = "PhotoOffloadEnabled";               // false (delete server evidence once the office agent holds a verified copy)
    public const string PhotoOffloadAfterDays = "PhotoOffloadAfterDays";           // 30

    // UX
    public const string SupportedLanguages = "SupportedLanguages";                 // "en,hi"
    public const string EnableVoiceGuidance = "EnableVoiceGuidance";               // true
    public const string TimeZoneId = "TimeZoneId";                                 // "India Standard Time"

    // ---------------- Enterprise modules (ENTERPRISE_MODULES_DESIGN §7). (m) = visible to the mobile app ----------------

    // Leave
    public const string ShortLeaveMaximumHours = "ShortLeaveMaximumHours";         // 2 (m)
    public const string ShortLeaveMaxPerMonth = "ShortLeaveMaxPerMonth";           // 2 (m)
    public const string AllowBackdatedShortLeave = "AllowBackdatedShortLeave";     // false (m)
    public const string ShortLeaveMinAdvanceMinutes = "ShortLeaveMinAdvanceMinutes"; // 0 (m)
    public const string ShiftStartTime = "ShiftStartTime";                         // "09:30" (m)
    public const string ShiftEndTime = "ShiftEndTime";                             // "18:30" (m)
    public const string LeaveApprovalLevels = "LeaveApprovalLevels";               // 1 (1..3)
    public const string AllowBackdatedLeave = "AllowBackdatedLeave";               // false (m)
    public const string LeaveMaxBackdatedDays = "LeaveMaxBackdatedDays";           // 3 (m)
    public const string AllowChangeFromDate = "AllowChangeFromDate";               // true (m)
    public const string LeaveBalanceValidationEnabled = "LeaveBalanceValidationEnabled"; // false (m)
    public const string LeaveHolidayCalculationMode = "LeaveHolidayCalculationMode"; // "WorkingDays" | "CalendarDays" (m)
    public const string WeeklyOffDays = "WeeklyOffDays";                           // "Sun" (comma separated) (m)
    public const string AllowWithdrawApproved = "AllowWithdrawApproved";           // true (m)
    public const string LeavePendingAlertHours = "LeavePendingAlertHours";         // 48

    // Salary slips
    public const string SalarySlipHistoryMonths = "SalarySlipHistoryMonths";       // 3 (m) 1..36
    public const string SalarySlipVerificationRequired = "SalarySlipVerificationRequired"; // true (m)
    public const string SalarySlipOfflineCacheEnabled = "SalarySlipOfflineCacheEnabled";   // false (m)
    public const string SalarySlipVerificationExpiryMinutes = "SalarySlipVerificationExpiryMinutes"; // 10 (m)
    public const string SalarySlipDownloadEnabled = "SalarySlipDownloadEnabled";   // true (m)
    public const string SalarySlipMaxVerificationAttempts = "SalarySlipMaxVerificationAttempts"; // 5
    public const string SalarySlipLockoutMinutes = "SalarySlipLockoutMinutes";     // 30

    // Broadcast
    public const string BroadcastEnabled = "BroadcastEnabled";                     // true (m)
    public const string BroadcastDefaultPriority = "BroadcastDefaultPriority";     // 1 (m)
    public const string BroadcastAcknowledgmentRequired = "BroadcastAcknowledgmentRequired"; // false (m)
    public const string BroadcastAlertCategory = "BroadcastAlertCategory";         // "EMERGENCY" (m)
    public const string BroadcastRetentionDays = "BroadcastRetentionDays";         // 365
    public const string BroadcastAllowScheduling = "BroadcastAllowScheduling";     // true (m)
    public const string BroadcastMaxRetries = "BroadcastMaxRetries";               // 5

    // Permissions
    public const string PermissionCacheExpiryMinutes = "PermissionCacheExpiryMinutes"; // 15 (m: app re-check interval)
    public const string OfflinePermissionValidityHours = "OfflinePermissionValidityHours"; // 72 (m)
    public const string DynamicMenuEnabled = "DynamicMenuEnabled";                 // true (m)
    public const string RequirePermissionRefreshAtLogin = "RequirePermissionRefreshAtLogin"; // true (m)

    // Device security / monitoring
    public const string GPSIntegrityCheckEnabled = "GPSIntegrityCheckEnabled";     // true (m)
    public const string DetectMockLocation = "DetectMockLocation";                 // true (m)
    public const string DetectConnectivityLoss = "DetectConnectivityLoss";         // true (m)
    public const string GPSGapAlertMinutes = "GPSGapAlertMinutes";                 // 15
    public const string ConnectivityGapAlertMinutes = "ConnectivityGapAlertMinutes"; // 30
    public const string LocationAccuracyThreshold = "LocationAccuracyThreshold";   // 100 (m)
    public const string MockLocationRiskThreshold = "MockLocationRiskThreshold";   // 3
    public const string GPSJumpSpeedThresholdKmh = "GPSJumpSpeedThresholdKmh";     // 180
    public const string DeviceIntegrityCheckEnabled = "DeviceIntegrityCheckEnabled"; // true (m)
    public const string DeviceIntegrityRequired = "DeviceIntegrityRequired";       // false
    public const string TrackingAlertEnabled = "TrackingAlertEnabled";             // true
    public const string TrackingAlertRecipients = "TrackingAlertRecipients";       // "" (comma-separated e-mails)
    public const string AuditRetentionDays = "AuditRetentionDays";                 // 730 (>= 365)
    public const string SecurityAlertEnabled = "SecurityAlertEnabled";             // true

    /// <summary>Enterprise keys the mobile app may receive (flag "(m)" in design §7).</summary>
    public static readonly IReadOnlyList<string> EnterpriseMobileVisible = new[]
    {
        ShortLeaveMaximumHours, ShortLeaveMaxPerMonth, AllowBackdatedShortLeave, ShortLeaveMinAdvanceMinutes, ShiftStartTime,
        ShiftEndTime, AllowBackdatedLeave, LeaveMaxBackdatedDays, AllowChangeFromDate, LeaveBalanceValidationEnabled,
        LeaveHolidayCalculationMode, WeeklyOffDays, AllowWithdrawApproved,
        SalarySlipHistoryMonths, SalarySlipVerificationRequired, SalarySlipOfflineCacheEnabled,
        SalarySlipVerificationExpiryMinutes, SalarySlipDownloadEnabled,
        BroadcastEnabled, BroadcastDefaultPriority, BroadcastAcknowledgmentRequired, BroadcastAlertCategory, BroadcastAllowScheduling,
        PermissionCacheExpiryMinutes, OfflinePermissionValidityHours, DynamicMenuEnabled, RequirePermissionRefreshAtLogin,
        GPSIntegrityCheckEnabled, DetectMockLocation, DetectConnectivityLoss, LocationAccuracyThreshold, DeviceIntegrityCheckEnabled
    };
}
