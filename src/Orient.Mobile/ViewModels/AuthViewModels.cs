using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Orient.Domain;
using Orient.Mobile.Data;
using Orient.Mobile.Services;
using Orient.Mobile.Services.Api;

namespace Orient.Mobile.ViewModels;

/// <summary>Shared company branding (cached profile + logo) for login / home / about.</summary>
public sealed partial class BrandingInfo : ObservableObject
{
    [ObservableProperty] private string _companyName = "";
    [ObservableProperty] private string? _tagline;
    [ObservableProperty] private ImageSource _logo = ImageSource.FromFile("orientone_logo.png");
    [ObservableProperty] private bool _hasCompanyLogo;

    public async Task LoadAsync(DataRefreshService refresh)
    {
        try
        {
            var (profile, logoPath) = await refresh.GetCompanyAsync();
            var hi = LocalizationManager.Instance.CurrentLanguage == "hi";
            CompanyName = profile == null ? LocalizationManager.T("App_Name")
                : hi && !string.IsNullOrWhiteSpace(profile.CompanyNameHindi) ? profile.CompanyNameHindi! : profile.CompanyName;
            Tagline = profile?.Tagline ?? LocalizationManager.T("App_Tagline");
            HasCompanyLogo = logoPath != null;
            Logo = logoPath != null ? ImageSource.FromFile(logoPath) : ImageSource.FromFile("orientone_logo.png");
        }
        catch (Exception)
        {
            CompanyName = LocalizationManager.T("App_Name");
        }
    }
}

public sealed partial class SplashViewModel : BaseViewModel
{
    private readonly AppFlow _flow;
    public SplashViewModel(AppFlow flow) => _flow = flow;
    public override async Task OnAppearingAsync()
    {
        // Let the spinning OrientOne globe be seen for a moment on start (brand moment), then continue.
        await Task.Delay(1100);
        await _flow.StartAsync();
    }
}

public sealed partial class ServerSetupViewModel : BaseViewModel
{
    private readonly ServerConfig _config;
    private readonly SessionService _session;
    private readonly DataRefreshService _refresh;

    public ServerSetupViewModel(ServerConfig config, SessionService session, DataRefreshService refresh)
    {
        _config = config;
        _session = session;
        _refresh = refresh;
        _url = config.BaseUri.ToString();
        _certPin = config.CertificatePinSha256;
    }

    [ObservableProperty] private string _url;
    [ObservableProperty] private string _certPin;
    [ObservableProperty] private string _currentPin = "";
    [ObservableProperty] private string _newPin = "";
    [ObservableProperty] private string _confirmPin = "";
    [ObservableProperty] private bool _hasSetupPin;
    [ObservableProperty] private bool _locked;

    public override async Task OnAppearingAsync()
    {
        HasSetupPin = await _config.HasSetupPinAsync();
        await _session.ReloadAsync();
        // Only before the first login on this device.
        Locked = _session.HasStoredSession;
        if (Locked) ErrorMessage = LocalizationManager.T("Setup_EnterPin");
    }

    [RelayCommand]
    private Task TestAsync() => RunAsync(async () =>
    {
        InfoMessage = null;
        if (!ServerConfig.TryNormalize(Url, out var uri)) { ErrorMessage = LocalizationManager.T("Setup_InvalidUrl"); return; }
        try
        {
            var result = await ApiClient.ProbeAsync(uri, CertPin, CancellationToken.None);
            InfoMessage = LocalizationManager.F("Setup_TestOk", result);
        }
        catch (ApiException ex)
        {
            ErrorMessage = ex.Kind == ApiErrorKind.Certificate ? LocalizationManager.T("Err_Certificate") : $"{LocalizationManager.T("Err_Network")} ({ex.Message})";
        }
    });

    [RelayCommand]
    private Task SaveAsync() => RunAsync(async () =>
    {
        if (Locked && !await _config.VerifySetupPinAsync(CurrentPin)) { ErrorMessage = LocalizationManager.T("Setup_PinWrong"); return; }
        if (!ServerConfig.TryNormalize(Url, out _)) { ErrorMessage = LocalizationManager.T("Setup_InvalidUrl"); return; }
        if (HasSetupPin && !await _config.VerifySetupPinAsync(CurrentPin)) { ErrorMessage = LocalizationManager.T("Setup_PinWrong"); return; }
        var wantsNewPin = !HasSetupPin || !string.IsNullOrEmpty(NewPin);
        if (wantsNewPin && (!IsValidPin(NewPin) || NewPin != ConfirmPin)) { ErrorMessage = LocalizationManager.T("Setup_PinInvalid"); return; }
        await _config.SaveAsync(Url, CertPin, wantsNewPin ? NewPin : null);
        CurrentPin = NewPin = ConfirmPin = "";
        await Dialogs.ToastAsync(LocalizationManager.T("Setup_Saved"));
        _ = _refresh.RefreshCompanyAsync(CancellationToken.None).ContinueWith(_ => { }, TaskScheduler.Default);
        await AppFlow.GoAsync(_session.HasStoredSession ? Routes.Unlock : Routes.Login);
    });

    [RelayCommand]
    private Task CancelAsync() => _config.IsConfigured ? AppFlow.GoAsync(_session.HasStoredSession ? Routes.Unlock : Routes.Login) : Task.CompletedTask;

    private static bool IsValidPin(string pin) => pin.Length is >= 6 and <= 12 && pin.All(char.IsDigit);
}

public sealed partial class LoginViewModel : BaseViewModel
{
    private readonly SessionService _session;
    private readonly AppFlow _flow;
    private readonly DataRefreshService _refresh;

    public LoginViewModel(SessionService session, AppFlow flow, DataRefreshService refresh)
    {
        _session = session;
        _flow = flow;
        _refresh = refresh;
    }

    public BrandingInfo Branding { get; } = new();

    [ObservableProperty] private string _employeeCode = "";
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private bool _showPassword;
    [ObservableProperty] private bool _canChangeServer;

    public string VersionText => LocalizationManager.F("Login_Version", $"{AppInfo.Current.VersionString} ({AppInfo.Current.BuildString})");

    public override async Task OnAppearingAsync()
    {
        await _session.ReloadAsync();
        if (string.IsNullOrEmpty(EmployeeCode) && _session.Session?.EmployeeCode is { Length: > 0 } code) EmployeeCode = code;
        CanChangeServer = !_session.HasStoredSession;
        await Branding.LoadAsync(_refresh);
        if (Connectivity.Current.NetworkAccess == NetworkAccess.Internet)
        {
            try
            {
                await _refresh.RefreshCompanyAsync(CancellationToken.None);
                await Branding.LoadAsync(_refresh);
            }
            catch (Exception) { /* branding is cosmetic; keep cached */ }
        }
    }

    [RelayCommand]
    private Task LoginAsync() => RunAsync(async () =>
    {
        if (string.IsNullOrWhiteSpace(EmployeeCode) || string.IsNullOrEmpty(Password))
        {
            ErrorMessage = LocalizationManager.T("Common_Required");
            return;
        }
        var result = await _session.LoginAsync(EmployeeCode, Password, CancellationToken.None);
        if (!result.Success)
        {
            ErrorMessage = result.Message ?? LocalizationManager.T("Err_Generic");
            return;
        }
        Password = "";
        if (!string.IsNullOrEmpty(result.Message)) await Dialogs.AlertAsync(result.Message);
        await _flow.ContinueAfterAuthAsync();
    });

    [RelayCommand]
    private async Task ForgotAsync()
    {
        if (string.IsNullOrWhiteSpace(EmployeeCode))
        {
            ErrorMessage = LocalizationManager.T("Login_EmployeeCode") + ": " + LocalizationManager.T("Common_Required");
            return;
        }
        var mobile = await Dialogs.PromptAsync(LocalizationManager.T("Login_ForgotPrompt"), LocalizationManager.T("Login_Forgot"), keyboard: Keyboard.Telephone, maxLength: 15);
        if (mobile == null) return;
        await RunAsync(async () =>
        {
            var (_, message) = await _session.ForgotPasswordAsync(EmployeeCode, mobile, CancellationToken.None);
            if (message != null) await Dialogs.AlertAsync(message);
        });
    }

    [RelayCommand]
    private void ToggleLanguage()
    {
        LocalizationManager.Instance.Toggle();
        OnPropertyChanged(nameof(VersionText));
        _ = Branding.LoadAsync(_refresh);
    }

    [RelayCommand]
    private Task ServerSettingsAsync() => AppFlow.GoAsync(Routes.ServerSetup);
}

public sealed partial class UnlockViewModel : BaseViewModel
{
    private readonly SessionService _session;
    private readonly AppFlow _flow;
    private readonly DataRefreshService _refresh;
    private bool _autoPrompted;

    public UnlockViewModel(SessionService session, AppFlow flow, DataRefreshService refresh)
    {
        _session = session;
        _flow = flow;
        _refresh = refresh;
    }

    public BrandingInfo Branding { get; } = new();

    [ObservableProperty] private string _employeeName = "";
    [ObservableProperty] private string _pin = "";
    [ObservableProperty] private string _password = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowUsePinLink))] private bool _usePassword;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowUsePinLink))] private bool _canUsePin;
    [ObservableProperty] private bool _canUseBiometric;

    /// <summary>"Use PIN instead" only makes sense while the password form is shown.</summary>
    public bool ShowUsePinLink => CanUsePin && UsePassword;
    [ObservableProperty] private string? _offlineUntilText;

    public override async Task OnAppearingAsync()
    {
        await _session.ReloadAsync();
        await Branding.LoadAsync(_refresh);
        if (!_session.HasStoredSession) { await AppFlow.GoAsync(Routes.Login); return; }
        var p = _session.Profile;
        EmployeeName = $"{(LocalizationManager.Instance.CurrentLanguage == "hi" && !string.IsNullOrEmpty(p?.FullNameHindi) ? p!.FullNameHindi : p?.FullName)} ({_session.Session!.EmployeeCode})";
        CanUsePin = _session.CanUsePin && !_session.OfflineAttemptsExhausted;
        CanUseBiometric = _session.CanUseBiometric;
        UsePassword = !CanUsePin && !CanUseBiometric;
        OfflineUntilText = _session.OfflineWindowOpen ? LocalizationManager.F("Unlock_OfflineUntil", Local(_session.Session.OfflineUntilUtc)) : null;
        if (CanUseBiometric && !_autoPrompted)
        {
            _autoPrompted = true;
            await BiometricAsync();
        }
    }

    [RelayCommand]
    private Task BiometricAsync() => RunAsync(async () =>
    {
        var r = await _session.UnlockWithBiometricAsync(CancellationToken.None);
        if (r.Success) await _flow.ContinueAfterAuthAsync();
        else if (r.Message != null) ErrorMessage = r.Message;
    });

    [RelayCommand]
    private Task UnlockAsync() => RunAsync(async () =>
    {
        LoginOutcome r;
        if (UsePassword)
        {
            if (string.IsNullOrEmpty(Password)) { ErrorMessage = LocalizationManager.T("Common_Required"); return; }
            // Online first (fresh tokens + new offline grant); offline verifier is used automatically when unreachable.
            r = await _session.LoginAsync(_session.Session!.EmployeeCode, Password, CancellationToken.None);
        }
        else
        {
            if (string.IsNullOrEmpty(Pin)) { ErrorMessage = LocalizationManager.T("Common_Required"); return; }
            r = await _session.UnlockWithPinAsync(Pin);
        }
        Pin = Password = "";
        if (!r.Success)
        {
            ErrorMessage = r.Message;
            CanUsePin = _session.CanUsePin && !_session.OfflineAttemptsExhausted;
            if (!CanUsePin) UsePassword = true;
            return;
        }
        await _flow.ContinueAfterAuthAsync();
    });

    [RelayCommand]
    private void SwitchMode() => UsePassword = !CanUsePin || !UsePassword;

    [RelayCommand]
    private Task OtherUserAsync() => AppFlow.GoAsync(Routes.Login);

    [RelayCommand]
    private void ToggleLanguage() => LocalizationManager.Instance.Toggle();
}

public sealed partial class ChangePasswordViewModel : BaseViewModel
{
    private readonly SessionService _session;
    private readonly SettingsService _settings;
    private readonly AppFlow _flow;

    public ChangePasswordViewModel(SessionService session, SettingsService settings, AppFlow flow)
    {
        _session = session;
        _settings = settings;
        _flow = flow;
    }

    [ObservableProperty] private string _currentPassword = "";
    [ObservableProperty] private string _newPassword = "";
    [ObservableProperty] private string _confirmPassword = "";

    [RelayCommand]
    private Task ChangeAsync() => RunAsync(async () =>
    {
        var min = (await _settings.GetAsync()).GetInt(SettingKeys.PasswordMinLength, 6, 64);
        if (string.IsNullOrEmpty(CurrentPassword)) { ErrorMessage = LocalizationManager.T("Common_Required"); return; }
        if (NewPassword.Length < min) { ErrorMessage = LocalizationManager.F("ChangePwd_TooShort", min); return; }
        if (NewPassword != ConfirmPassword) { ErrorMessage = LocalizationManager.T("ChangePwd_Mismatch"); return; }
        var (ok, message) = await _session.ChangePasswordAsync(CurrentPassword, NewPassword, CancellationToken.None);
        if (!ok) { ErrorMessage = message; return; }
        CurrentPassword = NewPassword = ConfirmPassword = "";
        await Dialogs.ToastAsync(LocalizationManager.T("ChangePwd_Done"));
        await _flow.ContinueAfterAuthAsync();
    });

    [RelayCommand]
    private Task SignOutAsync() => _session.LogoutAsync(CancellationToken.None);
}

public sealed partial class PermissionDisclosureViewModel : BaseViewModel
{
    private readonly IPlatformPermissions _permissions;
    private readonly LocalDatabase _db;
    private readonly AppFlow _flow;

    public PermissionDisclosureViewModel(IPlatformPermissions permissions, LocalDatabase db, AppFlow flow)
    {
        _permissions = permissions;
        _db = db;
        _flow = flow;
    }

    [ObservableProperty] private PermissionSnapshot? _status;

    public override Task OnAppearingAsync()
    {
        Status = _permissions.Get();
        return Task.CompletedTask;
    }

    [RelayCommand]
    private Task AcceptAsync() => RunAsync(async () =>
    {
        var fg = await _permissions.RequestForegroundLocationAsync();
        await _permissions.RequestNotificationsAsync();
        if (fg)
        {
            await Dialogs.AlertAsync(LocalizationManager.T("Disclosure_BackgroundHint"), LocalizationManager.T("Perm_Background"));
            await _permissions.RequestBackgroundLocationAsync();
        }
        await _permissions.RequestCameraAsync();
        Status = _permissions.Get();
        await _db.SetStateAsync(StateKeys.DisclosureAccepted, "1");
        if (!Status.IgnoringBatteryOptimizations)
        {
            if (await Dialogs.ConfirmAsync(LocalizationManager.T("Disclosure_BatteryHint"), LocalizationManager.T("Disclosure_Battery")))
                _permissions.RequestIgnoreBatteryOptimizations();
        }
        await _flow.ContinueAfterAuthAsync();
    });

    [RelayCommand]
    private async Task DeclineAsync()
    {
        await _db.SetStateAsync(StateKeys.DisclosureAccepted, "0");
        await Dialogs.AlertAsync(LocalizationManager.T("Disclosure_DeclinedNote"));
        await _flow.ContinueAfterAuthAsync();
    }

    [RelayCommand]
    private void OpenSettings() => _permissions.OpenAppSettings();

    [RelayCommand]
    private void Battery() => _permissions.RequestIgnoreBatteryOptimizations();
}

public sealed partial class UnlockSetupViewModel : BaseViewModel
{
    private readonly SessionService _session;
    private readonly LocalDatabase _db;
    private readonly AppFlow _flow;

    public UnlockSetupViewModel(SessionService session, LocalDatabase db, AppFlow flow)
    {
        _session = session;
        _db = db;
        _flow = flow;
    }

    [ObservableProperty] private bool _biometricAvailable;
    [ObservableProperty] private bool _enableBiometric;
    [ObservableProperty] private string _pin = "";
    [ObservableProperty] private string _pinConfirm = "";

    public override async Task OnAppearingAsync()
    {
        await _session.ReloadAsync();
        BiometricAvailable = _session.BiometricHardwareAvailable;
        EnableBiometric = _session.Session?.BiometricEnabled ?? BiometricAvailable;
    }

    [RelayCommand]
    private Task SaveAsync() => RunAsync(async () =>
    {
        if (!string.IsNullOrEmpty(Pin) || !string.IsNullOrEmpty(PinConfirm))
        {
            if (Pin.Length is < 4 or > 8 || !Pin.All(char.IsDigit) || Pin != PinConfirm)
            {
                ErrorMessage = LocalizationManager.T("UnlockSetup_PinInvalid");
                return;
            }
            await _session.SetPinAsync(Pin);
        }
        await _session.SetBiometricAsync(EnableBiometric && BiometricAvailable);
        await _db.SetStateAsync(StateKeys.UnlockSetupDone, "1");
        Pin = PinConfirm = "";
        await _flow.ContinueAfterAuthAsync();
    });

    [RelayCommand]
    private async Task SkipAsync()
    {
        await _db.SetStateAsync(StateKeys.UnlockSetupDone, "1");
        await _flow.ContinueAfterAuthAsync();
    }
}
