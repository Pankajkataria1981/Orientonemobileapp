using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Biometric;
using AndroidX.Core.Content;
using AndroidX.Fragment.App;
using Orient.Contracts.Auth;
using Orient.Mobile.Services;
using AContext = Android.App.Application;
using ASettings = Android.Provider.Settings;
using AUri = Android.Net.Uri;

namespace Orient.Mobile.Droid;

/// <summary>AndroidX BiometricPrompt. No biometric templates are stored by the app; the OS only answers success/failure.</summary>
public sealed class AndroidBiometricService : IBiometricService
{
    private const int Authenticators = BiometricManager.Authenticators.BiometricStrong | BiometricManager.Authenticators.BiometricWeak;

    public bool IsAvailable()
    {
        try { return BiometricManager.From(AContext.Context).CanAuthenticate(Authenticators) == BiometricManager.BiometricSuccess; }
        catch (Exception) { return false; }
    }

    public Task<BiometricOutcome> AuthenticateAsync(string title, string subtitle, string cancelText, CancellationToken ct)
    {
        if (Platform.CurrentActivity is not FragmentActivity activity || !IsAvailable())
            return Task.FromResult(BiometricOutcome.NotAvailable);
        var tcs = new TaskCompletionSource<BiometricOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            try
            {
                var prompt = new BiometricPrompt(activity, ContextCompat.GetMainExecutor(activity)!, new Callback(tcs));
                var info = new BiometricPrompt.PromptInfo.Builder()
                    .SetTitle(title)
                    .SetSubtitle(subtitle)
                    .SetNegativeButtonText(cancelText)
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

        // A single failed finger/face read: the prompt stays open, so we do not complete here.
        public override void OnAuthenticationFailed() { }

        public override void OnAuthenticationError(int errorCode, Java.Lang.ICharSequence errString) =>
            _tcs.TrySetResult(errorCode is BiometricPrompt.ErrorNegativeButton or BiometricPrompt.ErrorUserCanceled or BiometricPrompt.ErrorCanceled
                ? BiometricOutcome.Cancelled
                : errorCode is BiometricPrompt.ErrorLockout or BiometricPrompt.ErrorLockoutPermanent ? BiometricOutcome.Failed : BiometricOutcome.Error);
    }
}

/// <summary>APK installation through FileProvider + ACTION_VIEW (Android verifies the signature matches the installed app).</summary>
public sealed class AndroidApkInstaller : IApkInstaller
{
    public const string Authority = "com.orientfashions.fieldforce.updates";

    public bool CanRequestPackageInstalls() =>
        !OperatingSystem.IsAndroidVersionAtLeast(26) || (AContext.Context.PackageManager?.CanRequestPackageInstalls() ?? false);

    public void OpenInstallPermissionSettings()
    {
        var ctx = AContext.Context;
        var intent = new Intent(ASettings.ActionManageUnknownAppSources, AUri.Parse("package:" + ctx.PackageName));
        intent.AddFlags(ActivityFlags.NewTask);
        ctx.StartActivity(intent);
    }

    // In-app update install via the PackageInstaller session API. The legacy ACTION_VIEW package-archive intent used
    // before was unreliable on modern Android (intermittent Java.Lang.RuntimeException, and no success/failure signal);
    // the session API streams the APK in and reports the real outcome through a broadcast. Returns null on success,
    // else the failure reason to surface to the user.
    public async Task<string?> InstallAsync(string apkPath, CancellationToken ct)
    {
        var ctx = (Context)AContext.Context;
        var installer = ctx.PackageManager?.PackageInstaller ?? throw new InvalidOperationException("No PackageInstaller");
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiver = new InstallResultReceiver(tcs);
        var filter = new IntentFilter(InstallResultReceiver.Action);
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            ctx.RegisterReceiver(receiver, filter, ReceiverFlags.NotExported);
        else
            ctx.RegisterReceiver(receiver, filter);
        try
        {
            var sessionId = installer.CreateSession(new PackageInstaller.SessionParams(PackageInstallMode.FullInstall));
            using (var session = installer.OpenSession(sessionId))
            {
                var length = new FileInfo(apkPath).Length;
                using (var output = session.OpenWrite("orient", 0, length))
                {
                    using (var input = File.OpenRead(apkPath))
                        await input.CopyToAsync(output, ct);
                    session.Fsync(output);
                }
                var intent = new Intent(InstallResultReceiver.Action).SetPackage(ctx.PackageName);
                var flags = PendingIntentFlags.UpdateCurrent | (OperatingSystem.IsAndroidVersionAtLeast(31) ? PendingIntentFlags.Mutable : 0);
                var pending = PendingIntent.GetBroadcast(ctx, sessionId, intent, flags)!;
                session.Commit(pending.IntentSender);
            }
            using (ct.Register(() => tcs.TrySetCanceled(ct)))
                return await tcs.Task;
        }
        catch (System.OperationCanceledException) { return "Install cancelled."; }
        catch (Exception ex) { return ex.Message; }
        finally { try { ctx.UnregisterReceiver(receiver); } catch (Exception) { } }
    }

    /// <summary>Receives the PackageInstaller outcome: launches the system confirm prompt, then completes with null (success) or the failure reason.</summary>
    private sealed class InstallResultReceiver(TaskCompletionSource<string?> tcs) : BroadcastReceiver
    {
        public const string Action = "com.orientfashions.fieldforce.INSTALL_RESULT";

        public override void OnReceive(Context? context, Intent? intent)
        {
            const int pendingUserAction = -1, success = 0;
            var status = intent?.GetIntExtra("android.content.pm.extra.STATUS", 1) ?? 1;
            if (status == pendingUserAction)
            {
                var confirm = ConfirmIntent(intent!);
                if (confirm is null) { tcs.TrySetResult("The installer did not return a confirmation prompt."); return; }
                confirm.AddFlags(ActivityFlags.NewTask);
                try { (Platform.CurrentActivity ?? (Context)AContext.Context).StartActivity(confirm); }
                catch (Exception ex) { tcs.TrySetResult(ex.Message); }
                return;
            }
            if (status == success) { tcs.TrySetResult(null); return; }
            var msg = intent?.GetStringExtra("android.content.pm.extra.STATUS_MESSAGE");
            tcs.TrySetResult(string.IsNullOrWhiteSpace(msg) ? $"Install failed (code {status})." : msg);
        }

#pragma warning disable CA1422, CS0618 // typed GetParcelableExtra is API 33+; the obsolete overload works on all supported levels
        private static Intent? ConfirmIntent(Intent intent) => intent.GetParcelableExtra(Intent.ExtraIntent) as Intent;
#pragma warning restore CA1422, CS0618
    }

    /// <summary>Compares the downloaded archive with the installed app: same package name and a shared signing certificate.</summary>
    public string? CheckSameSigner(string apkPath)
    {
        try
        {
            var ctx = AContext.Context;
            var pm = ctx.PackageManager ?? throw new InvalidOperationException("No PackageManager");
            var self = ctx.PackageName!;
            var archive = ArchiveInfo(pm, apkPath);
            if (archive is null) return "The file is not a readable Android package.";
            if (archive.PackageName != self) return $"Package name {archive.PackageName} differs from {self}.";
            var mine = Signers(InstalledInfo(pm, self));
            var theirs = Signers(archive);
            if (mine.Count == 0 || theirs.Count == 0) return "Signing certificates could not be read.";
            return mine.Overlaps(theirs) ? null : "The signing certificate differs from the installed app.";
        }
        catch (Exception ex)
        {
            return "Signer check failed: " + ex.Message;
        }
    }

#pragma warning disable CA1422, CS0618 // the int-flag overloads are needed below Android 13 and 9 respectively
    private static PackageInfo? ArchiveInfo(PackageManager pm, string path) =>
        OperatingSystem.IsAndroidVersionAtLeast(33)
            ? pm.GetPackageArchiveInfo(path, PackageManager.PackageInfoFlags.Of((long)SignFlag))
            : pm.GetPackageArchiveInfo(path, SignFlag);

    private static PackageInfo InstalledInfo(PackageManager pm, string package) =>
        OperatingSystem.IsAndroidVersionAtLeast(33)
            ? pm.GetPackageInfo(package, PackageManager.PackageInfoFlags.Of((long)SignFlag))!
            : pm.GetPackageInfo(package, SignFlag)!;

    private static PackageInfoFlags SignFlag => OperatingSystem.IsAndroidVersionAtLeast(28) ? PackageInfoFlags.SigningCertificates : PackageInfoFlags.Signatures;

    private static HashSet<string> Signers(PackageInfo info)
    {
        IEnumerable<Signature>? sigs = OperatingSystem.IsAndroidVersionAtLeast(28)
            ? (info.SigningInfo?.HasMultipleSigners == true ? info.SigningInfo.GetApkContentsSigners() : info.SigningInfo?.GetSigningCertificateHistory())
            : info.Signatures;
        return (sigs ?? Array.Empty<Signature>())
            .Select(s => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(s.ToByteArray()!)))
            .ToHashSet(StringComparer.Ordinal);
    }
#pragma warning restore CA1422, CS0618
}

/// <summary>Runtime permissions and related system settings.</summary>
public sealed class AndroidPermissions : IPlatformPermissions
{
    private static bool Granted(string permission) =>
        ContextCompat.CheckSelfPermission(AContext.Context, permission) == Permission.Granted;

    public PermissionSnapshot Get()
    {
        var ctx = AContext.Context;
        var pm = (PowerManager?)ctx.GetSystemService(Context.PowerService);
        var location = new AndroidLocationService(Microsoft.Extensions.Logging.Abstractions.NullLogger<AndroidLocationService>.Instance);
        return new PermissionSnapshot(
            FineLocation: Granted(Android.Manifest.Permission.AccessFineLocation),
            BackgroundLocation: !OperatingSystem.IsAndroidVersionAtLeast(29) || Granted(Android.Manifest.Permission.AccessBackgroundLocation),
            Notifications: !OperatingSystem.IsAndroidVersionAtLeast(33) || Granted(Android.Manifest.Permission.PostNotifications),
            Camera: Granted(Android.Manifest.Permission.Camera),
            LocationServicesOn: location.IsLocationEnabled(),
            IgnoringBatteryOptimizations: pm?.IsIgnoringBatteryOptimizations(ctx.PackageName) ?? false);
    }

    public async Task<bool> RequestForegroundLocationAsync() =>
        await MainThread.InvokeOnMainThreadAsync(Permissions.RequestAsync<Permissions.LocationWhenInUse>) == PermissionStatus.Granted;

    /// <summary>On Android 11+ the system shows a settings page ("Allow all the time"); the user must choose it there.</summary>
    public async Task<bool> RequestBackgroundLocationAsync()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(29)) return true;
        if (Granted(Android.Manifest.Permission.AccessBackgroundLocation)) return true;
        return await MainThread.InvokeOnMainThreadAsync(Permissions.RequestAsync<Permissions.LocationAlways>) == PermissionStatus.Granted;
    }

    public async Task<bool> RequestNotificationsAsync()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33)) return true;
        return await MainThread.InvokeOnMainThreadAsync(Permissions.RequestAsync<Permissions.PostNotifications>) == PermissionStatus.Granted;
    }

    public async Task<bool> RequestCameraAsync() =>
        await MainThread.InvokeOnMainThreadAsync(Permissions.RequestAsync<Permissions.Camera>) == PermissionStatus.Granted;

    public async Task<bool> RequestMicrophoneAsync() =>
        await MainThread.InvokeOnMainThreadAsync(Permissions.RequestAsync<Permissions.Microphone>) == PermissionStatus.Granted;

    public void RequestIgnoreBatteryOptimizations()
    {
        var ctx = AContext.Context;
        try
        {
            var intent = new Intent(ASettings.ActionRequestIgnoreBatteryOptimizations, AUri.Parse("package:" + ctx.PackageName));
            intent.AddFlags(ActivityFlags.NewTask);
            ctx.StartActivity(intent);
        }
        catch (ActivityNotFoundException)
        {
            var intent = new Intent(ASettings.ActionIgnoreBatteryOptimizationSettings);
            intent.AddFlags(ActivityFlags.NewTask);
            ctx.StartActivity(intent);
        }
    }

    public void OpenAppSettings() => AppInfo.Current.ShowSettingsUI();

    public void OpenLocationSettings()
    {
        var intent = new Intent(ASettings.ActionLocationSourceSettings);
        intent.AddFlags(ActivityFlags.NewTask);
        AContext.Context.StartActivity(intent);
    }
}

public sealed class AndroidDeviceInfoProvider : IDeviceInfoProvider
{
    private readonly IDeviceSignalsService _signals;
    public AndroidDeviceInfoProvider(IDeviceSignalsService signals) => _signals = signals;

    public Orient.Contracts.Auth.DeviceInfo Build(Guid deviceId) => new()
    {
        DeviceId = deviceId,
        Platform = "android",
        Manufacturer = Microsoft.Maui.Devices.DeviceInfo.Current.Manufacturer,
        Model = Microsoft.Maui.Devices.DeviceInfo.Current.Model,
        OsVersion = Microsoft.Maui.Devices.DeviceInfo.Current.VersionString,
        AppVersion = AppInfo.Current.VersionString,
        AppBuild = int.TryParse(AppInfo.Current.BuildString, out var b) ? b : 0,
        HardwareId = _signals.GetHardwareId()
    };
}
