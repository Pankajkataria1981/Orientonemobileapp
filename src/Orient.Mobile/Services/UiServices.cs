using Microsoft.Extensions.Logging;
using Orient.Domain;
using Orient.Mobile.Views;

namespace Orient.Mobile.Services;

/// <summary>Optional spoken instructions (EnableVoiceGuidance) in the selected language. Everything works without it.</summary>
public sealed class VoiceGuidanceService
{
    private const string UserPrefKey = "orient.voice_enabled";
    private readonly SettingsService _settings;
    private readonly ILogger<VoiceGuidanceService> _log;
    private CancellationTokenSource? _cts;
    private Locale? _hindi, _english;
    private bool _localesLoaded;

    public VoiceGuidanceService(SettingsService settings, ILogger<VoiceGuidanceService> log)
    {
        _settings = settings;
        _log = log;
    }

    public bool AllowedByPolicy => _settings.Current.GetBool(SettingKeys.EnableVoiceGuidance);

    public bool UserEnabled
    {
        get => Preferences.Default.Get(UserPrefKey, true);
        set => Preferences.Default.Set(UserPrefKey, value);
    }

    public async Task SpeakKeyAsync(string resourceKey) => await SpeakAsync(LocalizationManager.T(resourceKey));

    public async Task SpeakAsync(string text)
    {
        if (!AllowedByPolicy || !UserEnabled || string.IsNullOrWhiteSpace(text)) return;
        try
        {
            _cts?.Cancel();
            _cts = new CancellationTokenSource();
            if (!_localesLoaded)
            {
                var locales = (await TextToSpeech.Default.GetLocalesAsync()).ToList();
                _hindi = locales.FirstOrDefault(l => l.Language.StartsWith("hi", StringComparison.OrdinalIgnoreCase));
                _english = locales.FirstOrDefault(l => l.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase) && (l.Country ?? "").Equals("IN", StringComparison.OrdinalIgnoreCase))
                           ?? locales.FirstOrDefault(l => l.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase));
                _localesLoaded = true;
            }
            var locale = LocalizationManager.Instance.CurrentLanguage == "hi" ? _hindi : _english;
            await TextToSpeech.Default.SpeakAsync(text, new SpeechOptions { Locale = locale }, _cts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _log.LogInformation("Voice guidance unavailable: {Err}", ex.Message); }
    }

    public void Stop() => _cts?.Cancel();
}

/// <summary>Opens the in-app camera page modally and returns the accepted capture (null if cancelled). No gallery picking exists.</summary>
public sealed class CaptureService
{
    private readonly IServiceProvider _services;

    public CaptureService(IServiceProvider services) => _services = services;

    public async Task<CaptureResult?> CaptureAsync(CaptureRequest request)
    {
        var granted = await _services.GetRequiredService<IPlatformPermissions>().RequestCameraAsync();
        if (!granted)
        {
            await Dialogs.AlertAsync(LocalizationManager.T("Perm_CameraDenied"));
            return null;
        }
        var page = _services.GetRequiredService<CameraCapturePage>();
        var task = page.Start(request);
        var nav = Shell.Current?.Navigation ?? Microsoft.Maui.Controls.Application.Current!.Windows[0].Page!.Navigation;
        await nav.PushModalAsync(page, animated: true);
        var result = await task;
        if (result != null)
            await _services.GetRequiredService<Enterprise.SecurityEventService>().AuditAsync("Camera", request.Mode == CaptureMode.Selfie ? "SelfieCaptured" : "PhotoCaptured",
                "Evidence", null, metadata: new Dictionary<string, string?> { ["kind"] = request.Kind.ToString() });
        return result;
    }
}

/// <summary>Localised dialog helpers.</summary>
public static class Dialogs
{
    private static Page? CurrentPage => Shell.Current?.CurrentPage ?? Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault()?.Page;

    public static Task AlertAsync(string message, string? title = null) =>
        MainThread.InvokeOnMainThreadAsync(() => CurrentPage?.DisplayAlertAsync(title ?? LocalizationManager.T("App_Name"), message, LocalizationManager.T("Common_OK")) ?? Task.CompletedTask);

    public static Task<bool> ConfirmAsync(string message, string? title = null, string? accept = null, string? cancel = null) =>
        MainThread.InvokeOnMainThreadAsync(() => CurrentPage?.DisplayAlertAsync(title ?? LocalizationManager.T("App_Name"), message,
            accept ?? LocalizationManager.T("Common_Yes"), cancel ?? LocalizationManager.T("Common_No")) ?? Task.FromResult(false));

    public static Task<string?> PromptAsync(string message, string? title = null, string? placeholder = null, Keyboard? keyboard = null, int maxLength = 200,
        string initialValue = "") =>
        MainThread.InvokeOnMainThreadAsync(() => CurrentPage?.DisplayPromptAsync(title ?? LocalizationManager.T("App_Name"), message,
            LocalizationManager.T("Common_OK"), LocalizationManager.T("Common_Cancel"), placeholder, maxLength, keyboard ?? Keyboard.Default, initialValue)
            ?? Task.FromResult<string?>(null));

    public static Task ToastAsync(string message) => MainThread.InvokeOnMainThreadAsync(async () =>
    {
        try
        {
            await CommunityToolkit.Maui.Alerts.Toast.Make(message, CommunityToolkit.Maui.Core.ToastDuration.Long).Show();
        }
        catch (Exception)
        {
            await AlertAsync(message);
        }
    });
}

/// <summary>Shell route names.</summary>
public static class Routes
{
    public const string Splash = "splash";
    public const string ServerSetup = "serversetup";
    public const string Login = "login";
    public const string Unlock = "unlock";
    public const string ChangePassword = "changepassword";
    public const string Disclosure = "disclosure";
    public const string UnlockSetup = "unlocksetup";
    public const string Home = "home";
    public const string Attendance = "attendance";
    public const string Duty = "duty";
    public const string Visits = "visits";
    public const string NewVisit = "newvisit";
    public const string VisitDetail = "visitdetail";
    public const string Fuel = "fuel";
    public const string FuelHistory = "fuelhistory";
    public const string MyAttendance = "myattendance";
    public const string MyRoute = "myroute";
    public const string Pending = "pending";
    public const string Notifications = "notifications";
    public const string Settings = "settings";
    // Enterprise modules (route names = Orient.Domain.MenuMap routes)
    public const string LeaveApply = "leaveapply";
    public const string MyLeave = "myleave";
    public const string LeaveApprovals = "leaveapprovals";
    /// <summary>Menu entry of salary slips: device unlock + verification page.</summary>
    public const string SalarySlips = "salaryslips";
    public const string SalaryList = "salarylist";
    public const string Inbox = "inbox";
    public const string BroadcastCreate = "broadcastcreate";
    public const string BroadcastReports = "broadcastreports";
    public const string TeamTracking = "teamtracking";
}

/// <summary>A page requested from outside the app (tapped notification), opened from Home once signed in.</summary>
public static class NotificationRouting
{
    private static string? _pending;
    public static void Request(string route) => _pending = route;
    public static string? Take() => Interlocked.Exchange(ref _pending, null);
}

/// <summary>
/// Deep-link protection: every guarded page checks its menu permission when it opens (design §9). Denied or an expired
/// offline snapshot ⇒ message and back. Pages are guarded even when opened by a route string from elsewhere.
/// </summary>
public static class PageGuard
{
    public static async Task<bool> CheckAsync(string menuKey)
    {
        var access = IPlatformApplication.Current?.Services.GetService<Enterprise.AccessService>();
        if (access == null) return false;
        await access.EnsureLoadedAsync();
        var decision = access.CanOpen(menuKey);
        if (decision == Orient.Mobile.Core.Enterprise.AccessDecision.Allowed) return true;
        await Dialogs.AlertAsync(LocalizationManager.T(decision == Orient.Mobile.Core.Enterprise.AccessDecision.SnapshotExpired
            ? "Access_Expired" : access.HasSnapshot ? "Access_Denied" : "Access_NotLoaded"));
        await MainThread.InvokeOnMainThreadAsync(async () =>
        {
            if (Shell.Current?.Navigation.NavigationStack.Count > 1) await Shell.Current.GoToAsync("..");
            else await AppFlow.GoAsync(Routes.Home);
        });
        return false;
    }
}
