using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Orient.Contracts;
using Orient.Mobile.Services;
using ASettings = Android.Provider.Settings;
using AContext = Android.App.Application;

namespace Orient.Mobile.Droid;

/// <summary>
/// Device integrity heuristics. These are RISK SIGNALS sent to the server, never proof:
/// rooted phones can hide su, and emulator heuristics can misfire on unusual ROMs.
/// </summary>
public sealed class AndroidDeviceSignals : IDeviceSignalsService
{
    private static readonly string[] SuPaths =
    {
        "/system/bin/su", "/system/xbin/su", "/sbin/su", "/su/bin/su", "/system/su", "/data/local/xbin/su", "/data/local/bin/su",
        "/data/local/su", "/system/sd/xbin/su", "/system/bin/failsafe/su", "/system/app/Superuser.apk", "/system/app/SuperSU.apk",
        "/sbin/.magisk", "/data/adb/magisk", "/cache/.disable_magisk"
    };

    private bool? _rootCache, _emulatorCache;

    public DeviceSignals Collect()
    {
        var ctx = AContext.Context;
        var (battery, charging) = GetBattery();
        return new DeviceSignals
        {
            MockLocationAppDetected = MockLocationAppSelected(ctx),
            DeveloperOptionsEnabled = GlobalInt(ctx, ASettings.Global.DevelopmentSettingsEnabled) == 1,
            RootIndicators = _rootCache ??= DetectRoot(),
            IsEmulator = _emulatorCache ??= DetectEmulator(),
            AutoTimeEnabled = GlobalInt(ctx, ASettings.Global.AutoTime) != 0,
            BatteryPercent = battery,
            IsCharging = charging,
            NetworkType = NetworkTypeName()
        };
    }

    public (int? Percent, bool? Charging) GetBattery()
    {
        try
        {
            var bm = (BatteryManager?)AContext.Context.GetSystemService(Context.BatteryService);
            if (bm == null) return (null, null);
            var pct = bm.GetIntProperty((int)BatteryProperty.Capacity);
            return (pct is >= 0 and <= 100 ? pct : null, bm.IsCharging);
        }
        catch (Exception) { return (null, null); }
    }

    public string? GetHardwareId()
    {
        try { return ASettings.Secure.GetString(AContext.Context.ContentResolver, ASettings.Secure.AndroidId); }
        catch (Exception) { return null; }
    }

    private static int GlobalInt(Context ctx, string? name)
    {
        try { return name == null ? 0 : ASettings.Global.GetInt(ctx.ContentResolver, name, 0); }
        catch (Exception) { return 0; }
    }

    /// <summary>
    /// Is any installed app allowed to act as the mock-location provider? (AppOps OPSTR_MOCK_LOCATION.)
    /// LIMITATION: from Android 11 package visibility hides most apps without QUERY_ALL_PACKAGES, so this can miss
    /// apps; the per-fix Location.isMock flag (always sent) is the authoritative signal.
    /// </summary>
    private static bool MockLocationAppSelected(Context ctx)
    {
        try
        {
            var appOps = (AppOpsManager?)ctx.GetSystemService(Context.AppOpsService);
            var pm = ctx.PackageManager;
            if (appOps == null || pm == null) return false;
            var packages = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? pm.GetInstalledPackages(PackageManager.PackageInfoFlags.Of((long)PackageInfoFlags.Permissions))
                : pm.GetInstalledPackages(PackageInfoFlags.Permissions);
            foreach (var p in packages)
            {
                if (p.PackageName == ctx.PackageName || p.RequestedPermissions == null) continue;
                if (!p.RequestedPermissions.Contains("android.permission.ACCESS_MOCK_LOCATION")) continue;
                var uid = p.ApplicationInfo?.Uid ?? -1;
                if (uid < 0) continue;
                int mode;
#pragma warning disable CA1422 // obsoleted on API 36 in favour of checkOpRawNoThrow-style APIs; still functional
                if (OperatingSystem.IsAndroidVersionAtLeast(29)) mode = (int)appOps.UnsafeCheckOpNoThrow(AppOpsManager.OpstrMockLocation!, uid, p.PackageName!);
#pragma warning restore CA1422
                else
                {
#pragma warning disable CA1422, CS0618
                    mode = (int)appOps.CheckOpNoThrow(AppOpsManager.OpstrMockLocation!, uid, p.PackageName!);
#pragma warning restore CA1422, CS0618
                }
                if (mode == (int)AppOpsManagerMode.Allowed) return true;
            }
        }
        catch (Exception) { }
        return false;
    }

    private static bool DetectRoot()
    {
        try
        {
            if ((Build.Tags ?? "").Contains("test-keys", StringComparison.OrdinalIgnoreCase)) return true;
            foreach (var p in SuPaths)
                if (File.Exists(p) || Directory.Exists(p)) return true;
        }
        catch (Exception) { }
        return false;
    }

    private static bool DetectEmulator()
    {
        string f = Build.Fingerprint ?? "", m = Build.Model ?? "", man = Build.Manufacturer ?? "", br = Build.Brand ?? "",
            dev = Build.Device ?? "", prod = Build.Product ?? "", hw = Build.Hardware ?? "";
        return f.StartsWith("generic", StringComparison.OrdinalIgnoreCase) || f.StartsWith("unknown", StringComparison.OrdinalIgnoreCase)
            || f.Contains("emulator", StringComparison.OrdinalIgnoreCase)
            || m.Contains("google_sdk", StringComparison.OrdinalIgnoreCase) || m.Contains("Emulator", StringComparison.OrdinalIgnoreCase)
            || m.Contains("Android SDK built for", StringComparison.OrdinalIgnoreCase)
            || man.Contains("Genymotion", StringComparison.OrdinalIgnoreCase)
            || (br.StartsWith("generic", StringComparison.OrdinalIgnoreCase) && dev.StartsWith("generic", StringComparison.OrdinalIgnoreCase))
            || prod.Contains("sdk_gphone", StringComparison.OrdinalIgnoreCase) || prod is "sdk" or "google_sdk" or "sdk_x86" or "vbox86p"
            || hw.Contains("goldfish", StringComparison.OrdinalIgnoreCase) || hw.Contains("ranchu", StringComparison.OrdinalIgnoreCase);
    }

    private static string? NetworkTypeName()
    {
        var profiles = Connectivity.Current.ConnectionProfiles.ToList();
        if (profiles.Contains(ConnectionProfile.WiFi)) return "wifi";
        if (profiles.Contains(ConnectionProfile.Cellular)) return "cellular";
        if (profiles.Contains(ConnectionProfile.Ethernet)) return "ethernet";
        return Connectivity.Current.NetworkAccess == NetworkAccess.None ? "none" : "other";
    }
}
