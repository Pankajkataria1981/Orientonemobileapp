using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Orient.Mobile.Droid;
using Orient.Mobile.Services;

namespace Orient.Mobile;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop,
    ScreenOrientation = ScreenOrientation.Portrait,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        TrackingForegroundService.EnsureChannel(this);
        HandleOpenRequest(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        HandleOpenRequest(intent);
    }

    /// <summary>A tapped message notification asks to open the inbox once the employee is signed in (page guards still apply).</summary>
    private static void HandleOpenRequest(Intent? intent)
    {
        var target = intent?.GetStringExtra(AndroidNotificationService.ExtraOpen);
        if (target == "inbox") NotificationRouting.Request(Routes.Inbox);
        intent?.RemoveExtra(AndroidNotificationService.ExtraOpen);
    }
}
