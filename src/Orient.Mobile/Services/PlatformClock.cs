namespace Orient.Mobile.Services;

/// <summary>Monotonic time sources for <see cref="Core.TrustedClock"/> (security review L-09).</summary>
public static class PlatformClock
{
    /// <summary>Milliseconds since boot including deep sleep (Android SystemClock.elapsedRealtime); not user-adjustable.</summary>
    public static long ElapsedMs =>
#if ANDROID
        Android.OS.SystemClock.ElapsedRealtime();
#else
        Environment.TickCount64;
#endif

    /// <summary>Android's boot counter (Settings.Global.BOOT_COUNT, API 24+); 0 when unavailable.</summary>
    public static long BootId
    {
        get
        {
#if ANDROID
            try
            {
                var resolver = Android.App.Application.Context.ContentResolver;
                return resolver is null ? 0 : Android.Provider.Settings.Global.GetInt(resolver, "boot_count", 0);
            }
            catch (Exception) { return 0; }
#else
            return 0;
#endif
        }
    }
}
