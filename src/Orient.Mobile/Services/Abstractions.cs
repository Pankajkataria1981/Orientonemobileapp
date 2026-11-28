using Orient.Contracts;
using Orient.Contracts.Auth;
using Orient.Mobile.Core;
using Orient.Mobile.Core.Ocr;

namespace Orient.Mobile.Services;

// Platform services. Android implementations live in Platforms/Android/Services and are registered in MauiProgram.

/// <summary>One-shot location fixes. Never fabricates coordinates: returns null when no fix arrives within the timeout.</summary>
public interface ILocationService
{
    Task<GeoFix?> GetCurrentFixAsync(TimeSpan timeout, CancellationToken ct);
    bool IsLocationEnabled();
}

/// <summary>Device integrity and battery signals (risk signals only, never proof).</summary>
public interface IDeviceSignalsService
{
    DeviceSignals Collect();
    (int? Percent, bool? Charging) GetBattery();
    /// <summary>Android ID (scoped to signing key) or null.</summary>
    string? GetHardwareId();
}

/// <summary>Starts/stops the Android foreground tracking service.</summary>
public interface ITrackingController
{
    bool IsRunning { get; }
    /// <returns>False when the OS refused to start the foreground service (reason in <paramref name="error"/>).</returns>
    bool Start(Guid dutySessionId, out string? error);
    /// <summary>Starts (or reconfigures) tracking in off-duty "safety" mode — no duty session, slower interval.
    /// The service itself drops to this mode, or stops, based on the server settings.</summary>
    bool StartSecurity(out string? error);
    void Stop();
}

public enum BiometricOutcome { Success, Failed, Cancelled, NotAvailable, Error }

public interface IBiometricService
{
    bool IsAvailable();
    Task<BiometricOutcome> AuthenticateAsync(string title, string subtitle, string cancelText, CancellationToken ct);
}

/// <summary>On-device OCR. When unavailable (no model / init failure), IsAvailable is false and RecognizeAsync returns an empty list.</summary>
public interface IOcrService
{
    bool IsAvailable { get; }
    Task<IReadOnlyList<OcrLine>> RecognizeAsync(byte[] jpeg, CancellationToken ct);
}

public sealed record ProcessedImage(byte[] Jpeg, int Width, int Height, ImageQuality Quality, FaceObservation? Face);

public interface IImageProcessor
{
    /// <summary>Decodes, applies EXIF rotation, downsizes to maxDimension, re-encodes JPEG, evaluates sharpness/brightness and (optionally) faces.</summary>
    Task<ProcessedImage> ProcessAsync(byte[] jpeg, int maxDimension, int quality, bool detectFaces, CancellationToken ct);
    /// <summary>Crops a centered region (fractions of the frame) and re-encodes JPEG — used to send OCR only the subject
    /// (the framing box) instead of the whole scene. Returns the input unchanged if the fractions are out of range.</summary>
    Task<byte[]> CropCenterAsync(byte[] jpeg, double widthFraction, double heightFraction, int quality, CancellationToken ct);
    /// <summary>Fast face detection on a (preview) frame. Returns FaceCount = 0 when none.</summary>
    Task<FaceObservation> DetectFacesAsync(byte[] jpeg, CancellationToken ct);
}

public interface IApkInstaller
{
    bool CanRequestPackageInstalls();
    void OpenInstallPermissionSettings();
    /// <summary>Installs the downloaded APK via the PackageInstaller session API. Returns null on success, else the failure reason.</summary>
    Task<string?> InstallAsync(string apkPath, CancellationToken ct);
    /// <summary>Security review L-05: null when the APK has this app's package name and signing certificate; otherwise the reason.</summary>
    string? CheckSameSigner(string apkPath);
}

public interface IBackgroundSyncScheduler
{
    void SchedulePeriodic(int intervalMinutes);
    void Cancel();
}

public sealed record PermissionSnapshot(bool FineLocation, bool BackgroundLocation, bool Notifications, bool Camera, bool LocationServicesOn, bool IgnoringBatteryOptimizations);

public interface IPlatformPermissions
{
    PermissionSnapshot Get();
    Task<bool> RequestForegroundLocationAsync();
    Task<bool> RequestBackgroundLocationAsync();
    Task<bool> RequestNotificationsAsync();
    Task<bool> RequestCameraAsync();
    Task<bool> RequestMicrophoneAsync();
    void RequestIgnoreBatteryOptimizations();
    void OpenAppSettings();
    void OpenLocationSettings();
}

public interface IDeviceInfoProvider
{
    Orient.Contracts.Auth.DeviceInfo Build(Guid deviceId);
}

// ------------------------------------------------ Enterprise modules ------------------------------------------------

/// <summary>
/// Local notifications on the channels orient_normal / orient_important / orient_emergency (Domain.NotificationChannels),
/// each with its own generated tone. Do-not-disturb and silent mode are respected; sound is never guaranteed.
/// </summary>
public interface ILocalNotificationService
{
    void EnsureChannels();
    /// <summary>False when the OS does not allow notifications (Android 13+ permission not granted / app notifications off).</summary>
    bool CanPost { get; }
    void Show(int notificationId, string channelId, string title, string body);
}

/// <summary>Network state from the OS (Android ConnectivityManager.NetworkCallback: transports + validated internet).</summary>
public interface INetworkMonitor
{
    event EventHandler<Orient.Mobile.Core.Enterprise.NetworkObservation>? Changed;
    void Start();
    Orient.Mobile.Core.Enterprise.NetworkObservation Current();
}

/// <summary>Location permission / services / background-restriction state (for GPS integrity events).</summary>
public interface ILocationStateProbe
{
    Orient.Mobile.Core.Enterprise.LocationStateObservation Probe(bool fixRecent, double? lastAccuracy, double? latitude, double? longitude);
}

/// <summary>Root / debug indicators (heuristics, never proof).</summary>
public interface IDeviceSecurityProbe
{
    Orient.Mobile.Core.Enterprise.DeviceProbe Probe();
}

/// <summary>Files handed to other apps: PDF/image viewer via FileProvider, public Downloads via MediaStore.</summary>
public interface IFileService
{
    /// <summary>App-private cache folder whose files may be shared read-only with a viewer (FileProvider).</summary>
    string ShareableCacheFolder { get; }
    /// <summary>Opens the file in an external viewer with a temporary read grant. False when no viewer app exists.</summary>
    bool OpenWithViewer(string path, string contentType);
    /// <summary>Saves a copy to the public Downloads collection; returns a display location.</summary>
    Task<string> SaveToDownloadsAsync(byte[] content, string fileName, string contentType, CancellationToken ct);
}

/// <summary>Device unlock confirmation (biometric or screen lock PIN/pattern/password) before showing sensitive data.</summary>
public interface IDeviceAuthenticator
{
    /// <summary>The phone has a secure lock screen (KeyguardManager.isDeviceSecure).</summary>
    bool IsDeviceSecure { get; }
    Task<BiometricOutcome> ConfirmAsync(string title, string subtitle, CancellationToken ct);
}

/// <summary>
/// Push token source. The shipped implementation is <see cref="NoPushTokenProvider"/> (no Firebase in the app): the inbox is
/// pulled on sync, heartbeat and the WorkManager job instead.
/// </summary>
public interface IPushTokenProvider
{
    bool IsSupported { get; }
    Task<string?> GetTokenAsync(CancellationToken ct);
}

public sealed class NoPushTokenProvider : IPushTokenProvider
{
    public bool IsSupported => false;
    public Task<string?> GetTokenAsync(CancellationToken ct) => Task.FromResult<string?>(null);
}
