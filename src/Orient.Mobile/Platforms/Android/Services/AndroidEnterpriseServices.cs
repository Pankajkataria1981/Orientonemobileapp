using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.Net;
using Android.OS;
using AndroidX.Biometric;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using AndroidX.Fragment.App;
using Microsoft.Extensions.Logging;
using Orient.Domain;
using Orient.Mobile.Core.Enterprise;
using Orient.Mobile.Services;
using AContext = Android.App.Application;
using ASettings = Android.Provider.Settings;
using AUri = Android.Net.Uri;

namespace Orient.Mobile.Droid;

/// <summary>
/// Notification channels orient_normal / orient_important / orient_emergency, each with its own generated tone
/// (Resources/raw/tone_*.wav, synthesised by tools/generate_tones.py). Usage = NOTIFICATION, no DND bypass: the OS decides
/// whether a sound is played (silent / do-not-disturb are respected), so sound is never guaranteed.
/// </summary>
public sealed class AndroidNotificationService : ILocalNotificationService
{
    public const string ExtraOpen = "orient.open";
    private readonly ILogger<AndroidNotificationService> _log;
    private bool _channelsReady;

    public AndroidNotificationService(ILogger<AndroidNotificationService> log) => _log = log;

    public bool CanPost
    {
        get
        {
            var ctx = AContext.Context;
            if (OperatingSystem.IsAndroidVersionAtLeast(33)
                && ContextCompat.CheckSelfPermission(ctx, Android.Manifest.Permission.PostNotifications) != Permission.Granted) return false;
            return NotificationManagerCompat.From(ctx)?.AreNotificationsEnabled() ?? false;
        }
    }

    public void EnsureChannels()
    {
        if (_channelsReady || !OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        try
        {
            var ctx = AContext.Context;
            var nm = (NotificationManager?)ctx.GetSystemService(Context.NotificationService);
            if (nm == null) return;
            Create(nm, ctx, NotificationChannels.Normal, "Channel_Normal", NotificationImportance.Default, Resource.Raw.tone_normal, null);
            Create(nm, ctx, NotificationChannels.Important, "Channel_Important", NotificationImportance.High, Resource.Raw.tone_important,
                new long[] { 0, 250, 150, 250 });
            Create(nm, ctx, NotificationChannels.Emergency, "Channel_Emergency", NotificationImportance.High, Resource.Raw.tone_emergency,
                new long[] { 0, 600, 200, 600, 200, 600 });
            _channelsReady = true;
        }
        catch (Exception ex) { _log.LogWarning(ex, "Notification channels could not be created"); }
    }

    private static void Create(NotificationManager nm, Context ctx, string id, string nameKey, NotificationImportance importance, int rawTone, long[]? vibration)
    {
        if (nm.GetNotificationChannel(id) != null) return; // a channel's sound/importance cannot change after creation
        var channel = new NotificationChannel(id, LocalizationManager.T(nameKey), importance)
        {
            Description = LocalizationManager.T(nameKey + "_Description")
        };
        var sound = AUri.Parse($"{ContentResolver.SchemeAndroidResource}://{ctx.PackageName}/{rawTone}")!;
        var attrs = new AudioAttributes.Builder()
            .SetUsage(AudioUsageKind.Notification)!
            .SetContentType(AudioContentType.Sonification)!
            .Build()!;
        channel.SetSound(sound, attrs);
        if (vibration != null)
        {
            channel.EnableVibration(true);
            channel.SetVibrationPattern(vibration);
        }
        channel.SetShowBadge(true);
        nm.CreateNotificationChannel(channel);
    }

    public void Show(int notificationId, string channelId, string title, string body)
    {
        EnsureChannels();
        if (!CanPost) return;
        var ctx = AContext.Context;
        var open = ctx.PackageManager?.GetLaunchIntentForPackage(ctx.PackageName!) ?? new Intent(ctx, typeof(MainActivity));
        open.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        open.PutExtra(ExtraOpen, channelId == NotificationChannels.Important && notificationId < 10_000 ? "home" : "inbox");
        var pending = PendingIntent.GetActivity(ctx, notificationId, open, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        var builder = new NotificationCompat.Builder(ctx, channelId);
        builder.SetContentTitle(title);
        builder.SetContentText(body);
        builder.SetStyle(new NotificationCompat.BigTextStyle().BigText(body));
        builder.SetSmallIcon(Resource.Drawable.ic_stat_message);
        builder.SetAutoCancel(true);
        builder.SetCategory(channelId == NotificationChannels.Emergency ? NotificationCompat.CategoryAlarm : NotificationCompat.CategoryMessage);
        builder.SetPriority(channelId == NotificationChannels.Normal ? NotificationCompat.PriorityDefault : NotificationCompat.PriorityHigh);
        builder.SetContentIntent(pending);
        try { NotificationManagerCompat.From(ctx)?.Notify(notificationId, builder.Build()!); }
        catch (Java.Lang.SecurityException ex) { _log.LogInformation("Notification not allowed: {Err}", ex.Message); }
    }
}

/// <summary>
/// ConnectivityManager.NetworkCallback over all networks with INTERNET: tracks Wi-Fi / cellular transports and whether the
/// OS validated real internet access. Reports facts only (never "mobile data switched off").
/// </summary>
public sealed class AndroidNetworkMonitor : INetworkMonitor
{
    private readonly Dictionary<string, NetworkCapabilities?> _networks = new();
    private readonly object _lock = new();
    private Callback? _callback;

    public event EventHandler<NetworkObservation>? Changed;

    public void Start()
    {
        if (_callback != null) return;
        var cm = (ConnectivityManager?)AContext.Context.GetSystemService(Context.ConnectivityService);
        if (cm == null) return;
        // Seed with the active network so the first observation is not "nothing".
        var active = cm.ActiveNetwork;
        if (active != null) lock (_lock) _networks[active.ToString()] = cm.GetNetworkCapabilities(active);
        _callback = new Callback(this);
        var request = new NetworkRequest.Builder().AddCapability(NetCapability.Internet)!.Build()!;
        cm.RegisterNetworkCallback(request, _callback);
    }

    public NetworkObservation Current()
    {
        lock (_lock)
        {
            var caps = _networks.Values.Where(c => c != null).Select(c => c!).ToList();
            var wifi = caps.Any(c => c.HasTransport(TransportType.Wifi));
            var cell = caps.Any(c => c.HasTransport(TransportType.Cellular));
            var eth = caps.Any(c => c.HasTransport(TransportType.Ethernet));
            var validated = caps.Any(c => c.HasCapability(NetCapability.Validated));
            return new NetworkObservation(wifi, cell, validated, wifi ? "wifi" : cell ? "cellular" : eth ? "ethernet" : caps.Count > 0 ? "other" : "none");
        }
    }

    private void Update(Network network, NetworkCapabilities? caps, bool lost)
    {
        lock (_lock)
        {
            if (lost) _networks.Remove(network.ToString());
            else _networks[network.ToString()] = caps;
        }
        Changed?.Invoke(this, Current());
    }

    private sealed class Callback : ConnectivityManager.NetworkCallback
    {
        private readonly AndroidNetworkMonitor _owner;
        public Callback(AndroidNetworkMonitor owner) => _owner = owner;
        public override void OnCapabilitiesChanged(Network network, NetworkCapabilities networkCapabilities) => _owner.Update(network, networkCapabilities, false);
        public override void OnLost(Network network) => _owner.Update(network, null, true);
    }
}

/// <summary>Location permission / services / background restriction (ActivityManager.isBackgroundRestricted, API 28+).</summary>
public sealed class AndroidLocationStateProbe : ILocationStateProbe
{
    private readonly ILocationService _location;
    public AndroidLocationStateProbe(ILocationService location) => _location = location;

    public LocationStateObservation Probe(bool fixRecent, double? lastAccuracy, double? latitude, double? longitude)
    {
        var ctx = AContext.Context;
        bool Granted(string p) => ContextCompat.CheckSelfPermission(ctx, p) == Permission.Granted;
        var fine = Granted(Android.Manifest.Permission.AccessFineLocation) || Granted(Android.Manifest.Permission.AccessCoarseLocation);
        var background = !OperatingSystem.IsAndroidVersionAtLeast(29) || Granted(Android.Manifest.Permission.AccessBackgroundLocation);
        var restricted = false;
        if (OperatingSystem.IsAndroidVersionAtLeast(28))
        {
            try { restricted = ((ActivityManager?)ctx.GetSystemService(Context.ActivityService))?.IsBackgroundRestricted ?? false; }
            catch (Exception) { restricted = false; }
        }
        return new LocationStateObservation(fine, background, _location.IsLocationEnabled(), restricted, fixRecent, lastAccuracy, latitude, longitude);
    }
}

/// <summary>Root / debug indicators. Heuristics only: a rooted phone can hide them, a custom ROM can trigger them.</summary>
public sealed class AndroidDeviceSecurityProbe : IDeviceSecurityProbe
{
    private static readonly string[] SuPaths =
    {
        "/system/bin/su", "/system/xbin/su", "/sbin/su", "/su/bin/su", "/system/su", "/data/local/xbin/su", "/data/local/bin/su",
        "/data/local/su", "/system/sd/xbin/su", "/system/bin/failsafe/su", "/system/app/Superuser.apk", "/system/app/SuperSU.apk",
        "/sbin/.magisk", "/data/adb/magisk", "/cache/.disable_magisk"
    };

    public DeviceProbe Probe()
    {
        var ctx = AContext.Context;
        var found = new List<string>();
        foreach (var p in SuPaths)
        {
            try { if (File.Exists(p) || Directory.Exists(p)) found.Add(p); } catch (Exception) { }
        }
        return new DeviceProbe(found, Build.Tags, ReadDebuggable(), Build.Type,
            GlobalInt(ctx, ASettings.Global.DevelopmentSettingsEnabled) == 1, GlobalInt(ctx, ASettings.Global.AdbEnabled) == 1,
            Android.OS.Debug.IsDebuggerConnected || System.Diagnostics.Debugger.IsAttached);
    }

    private static int GlobalInt(Context ctx, string? name)
    {
        try { return name == null ? 0 : ASettings.Global.GetInt(ctx.ContentResolver, name, 0); }
        catch (Exception) { return 0; }
    }

    /// <summary>ro.debuggable via android.os.SystemProperties (non-SDK; null when the OS blocks the lookup).</summary>
    private static bool? ReadDebuggable()
    {
        try
        {
            var cls = Java.Lang.Class.ForName("android.os.SystemProperties");
            var get = cls.GetMethod("get", Java.Lang.Class.FromType(typeof(Java.Lang.String)));
            var value = get.Invoke(null, new Java.Lang.String("ro.debuggable"))?.ToString();
            return value switch { "1" => true, "0" => false, _ => null };
        }
        catch (Exception) { return null; }
    }
}

/// <summary>FileProvider viewer intents (read grant only) and MediaStore Downloads.</summary>
public sealed class AndroidFileService : IFileService
{
    private readonly ILogger<AndroidFileService> _log;
    public AndroidFileService(ILogger<AndroidFileService> log) => _log = log;

    /// <summary>cache/shared — exposed through the app's FileProvider (paths: Resources/xml/update_file_paths.xml).</summary>
    public string ShareableCacheFolder
    {
        get
        {
            var dir = Path.Combine(FileSystem.CacheDirectory, "shared");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public bool OpenWithViewer(string path, string contentType)
    {
        var ctx = Platform.CurrentActivity ?? (Context)AContext.Context;
        try
        {
            var uri = AndroidX.Core.Content.FileProvider.GetUriForFile(ctx, AndroidApkInstaller.Authority, new Java.IO.File(path));
            var intent = new Intent(Intent.ActionView);
            intent.SetDataAndType(uri, contentType);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
            ctx.StartActivity(intent);
            return true;
        }
        catch (ActivityNotFoundException)
        {
            return false;
        }
        catch (Java.Lang.IllegalArgumentException ex)
        {
            _log.LogWarning("File not shareable: {Err}", ex.Message);
            return false;
        }
    }

    public async Task<string> SaveToDownloadsAsync(byte[] content, string fileName, string contentType, CancellationToken ct)
    {
        var ctx = AContext.Context;
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            var resolver = ctx.ContentResolver ?? throw new InvalidOperationException("No ContentResolver");
            var values = new ContentValues();
            values.Put("_display_name", fileName);
            values.Put("mime_type", contentType);
            values.Put("relative_path", Android.OS.Environment.DirectoryDownloads);
            values.Put("is_pending", 1);
            var uri = resolver.Insert(Android.Provider.MediaStore.Downloads.ExternalContentUri, values)
                      ?? throw new IOException("Downloads entry could not be created");
            try
            {
                await using (var stream = resolver.OpenOutputStream(uri) ?? throw new IOException("Downloads entry could not be opened"))
                    await stream.WriteAsync(content, ct);
                var done = new ContentValues();
                done.Put("is_pending", 0);
                resolver.Update(uri, done, null, null);
            }
            catch
            {
                resolver.Delete(uri, null, null);
                throw;
            }
            return Android.OS.Environment.DirectoryDownloads + "/" + fileName;
        }

        // Android 8–9: public Downloads folder needs WRITE_EXTERNAL_STORAGE (declared with maxSdkVersion 28).
        var status = await MainThread.InvokeOnMainThreadAsync(Microsoft.Maui.ApplicationModel.Permissions.RequestAsync<Microsoft.Maui.ApplicationModel.Permissions.StorageWrite>);
        if (status != PermissionStatus.Granted) throw new UnauthorizedAccessException(LocalizationManager.T("Perm_StorageDenied"));
#pragma warning disable CA1422, CS0618 // API < 29 path only
        var dir = Android.OS.Environment.GetExternalStoragePublicDirectory(Android.OS.Environment.DirectoryDownloads)!.AbsolutePath;
#pragma warning restore CA1422, CS0618
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, fileName);
        await File.WriteAllBytesAsync(target, content, ct);
        MediaScannerConnection.ScanFile(ctx, new[] { target }, new[] { contentType }, null);
        return target;
    }
}

/// <summary>
/// Device unlock confirmation with AndroidX BiometricPrompt allowing BIOMETRIC_WEAK or the screen-lock credential
/// (PIN / pattern / password). AndroidX falls back to KeyguardManager's confirm-credential screen on older Android.
/// </summary>
public sealed class AndroidDeviceAuthenticator : IDeviceAuthenticator
{
    private const int Authenticators = BiometricManager.Authenticators.BiometricWeak | BiometricManager.Authenticators.DeviceCredential;

    public bool IsDeviceSecure
    {
        get
        {
            try { return ((KeyguardManager?)AContext.Context.GetSystemService(Context.KeyguardService))?.IsDeviceSecure ?? false; }
            catch (Exception) { return false; }
        }
    }

    public Task<BiometricOutcome> ConfirmAsync(string title, string subtitle, CancellationToken ct)
    {
        if (Platform.CurrentActivity is not FragmentActivity activity) return Task.FromResult(BiometricOutcome.NotAvailable);
        try
        {
            if (BiometricManager.From(activity).CanAuthenticate(Authenticators) != BiometricManager.BiometricSuccess)
                return Task.FromResult(BiometricOutcome.NotAvailable);
        }
        catch (Exception) { return Task.FromResult(BiometricOutcome.NotAvailable); }

        var tcs = new TaskCompletionSource<BiometricOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            try
            {
                var prompt = new BiometricPrompt(activity, ContextCompat.GetMainExecutor(activity)!, new Callback(tcs));
                // No negative button: it is not allowed together with DEVICE_CREDENTIAL (the system shows its own cancel).
                var info = new BiometricPrompt.PromptInfo.Builder()
                    .SetTitle(title)
                    .SetSubtitle(subtitle)
                    .SetAllowedAuthenticators(Authenticators)
                    .Build();
                ct.Register(() => MainThread.BeginInvokeOnMainThread(prompt.CancelAuthentication));
                prompt.Authenticate(info);
            }
            catch (Exception)
            {
                tcs.TrySetResult(BiometricOutcome.Error);
            }
        });
        return tcs.Task;
    }

    private sealed class Callback : BiometricPrompt.AuthenticationCallback
    {
        private readonly TaskCompletionSource<BiometricOutcome> _tcs;
        public Callback(TaskCompletionSource<BiometricOutcome> tcs) => _tcs = tcs;
        public override void OnAuthenticationSucceeded(BiometricPrompt.AuthenticationResult result) => _tcs.TrySetResult(BiometricOutcome.Success);
        public override void OnAuthenticationFailed() { }
        public override void OnAuthenticationError(int errorCode, Java.Lang.ICharSequence errString) =>
            _tcs.TrySetResult(errorCode is BiometricPrompt.ErrorNegativeButton or BiometricPrompt.ErrorUserCanceled or BiometricPrompt.ErrorCanceled
                ? BiometricOutcome.Cancelled : BiometricOutcome.Failed);
    }
}
