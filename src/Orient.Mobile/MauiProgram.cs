using CommunityToolkit.Maui;
using Microsoft.Extensions.Logging;
using Orient.Mobile.Data;
using Orient.Mobile.Services;
using Orient.Mobile.Services.Api;
using Orient.Mobile.Services.Business;
using Orient.Mobile.Services.Enterprise;
using Orient.Mobile.Services.Sync;
using Orient.Mobile.ViewModels;
using Orient.Mobile.Views;
#if ANDROID
using Orient.Mobile.Droid;
#endif

namespace Orient.Mobile;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .UseMauiCommunityToolkit()
            .UseMauiCommunityToolkitCamera()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
            });

#if DEBUG
        builder.Logging.AddDebug();
#endif
#if ANDROID
        InputStyling.Apply();
#endif

        var s = builder.Services;

        // Security, storage, API
        s.AddSingleton<SecureKeyStore>();
        s.AddSingleton<ServerConfig>();
        s.AddSingleton<LocalDatabase>();
        s.AddSingleton<AuthTokenStore>();
        s.AddSingleton<ApiClient>();
        s.AddSingleton<EvidenceStore>();
        s.AddSingleton<OutboxWriter>();

        // App services
        s.AddSingleton<AppState>();
        s.AddSingleton<SettingsService>();
        s.AddSingleton<SessionService>();
        s.AddSingleton<SyncEngine>();
        s.AddSingleton<DataRefreshService>();
        s.AddSingleton<TrackingRecorder>();
        s.AddSingleton<FieldContextService>();
        s.AddSingleton<AttendanceService>();
        s.AddSingleton<DutyService>();
        s.AddSingleton<VisitService>();
        s.AddSingleton<FuelService>();
        s.AddSingleton<ServerOcrClient>();
        s.AddSingleton<AppUpdateService>();
        s.AddSingleton<VoiceGuidanceService>();
        s.AddSingleton<CaptureService>();
        s.AddSingleton<AppFlow>();

        // Enterprise modules (access control, leave, salary slips, broadcast, device security monitoring)
        s.AddSingleton<SecurityEventService>();
        s.AddSingleton<AccessService>();
        s.AddSingleton<LeaveService>();
        s.AddSingleton<BroadcastService>();
        s.AddSingleton<SalarySlipService>();
        s.AddSingleton<DeviceMonitoringService>();
        s.AddSingleton<EnterpriseSync>();
        // No Firebase in this build: the inbox is pulled (sync / heartbeat / WorkManager). See docs/MOBILE.md §13.
        s.AddSingleton<IPushTokenProvider, NoPushTokenProvider>();

        // Platform services (Android implementations behind interfaces)
#if ANDROID
        s.AddSingleton<ILocalNotificationService, AndroidNotificationService>();
        s.AddSingleton<INetworkMonitor, AndroidNetworkMonitor>();
        s.AddSingleton<ILocationStateProbe, AndroidLocationStateProbe>();
        s.AddSingleton<IDeviceSecurityProbe, AndroidDeviceSecurityProbe>();
        s.AddSingleton<IFileService, AndroidFileService>();
        s.AddSingleton<IDeviceAuthenticator, AndroidDeviceAuthenticator>();
        s.AddSingleton<ILocationService, AndroidLocationService>();
        s.AddSingleton<IDeviceSignalsService, AndroidDeviceSignals>();
        s.AddSingleton<ITrackingController, AndroidTrackingController>();
        s.AddSingleton<IBiometricService, AndroidBiometricService>();
        s.AddSingleton<IOcrService, MlKitOcrService>();
        s.AddSingleton<IImageProcessor, AndroidImageProcessor>();
        s.AddSingleton<IApkInstaller, AndroidApkInstaller>();
        s.AddSingleton<IBackgroundSyncScheduler, WorkManagerSyncScheduler>();
        s.AddSingleton<IPlatformPermissions, AndroidPermissions>();
        s.AddSingleton<IDeviceInfoProvider, AndroidDeviceInfoProvider>();
#endif

        // Shell, pages and view models
        s.AddSingleton<AppShell>();
        AddPage<SplashPage, SplashViewModel>(s);
        AddPage<ServerSetupPage, ServerSetupViewModel>(s);
        AddPage<LoginPage, LoginViewModel>(s);
        AddPage<UnlockPage, UnlockViewModel>(s);
        AddPage<ChangePasswordPage, ChangePasswordViewModel>(s);
        AddPage<PermissionDisclosurePage, PermissionDisclosureViewModel>(s);
        AddPage<UnlockSetupPage, UnlockSetupViewModel>(s);
        AddPage<HomePage, HomeViewModel>(s);
        AddPage<AttendancePage, AttendanceViewModel>(s);
        AddPage<DutyPage, DutyViewModel>(s);
        AddPage<VisitsPage, VisitsViewModel>(s);
        AddPage<NewVisitPage, NewVisitViewModel>(s);
        AddPage<VisitDetailPage, VisitDetailViewModel>(s);
        AddPage<FuelWizardPage, FuelWizardViewModel>(s);
        AddPage<FuelHistoryPage, FuelHistoryViewModel>(s);
        AddPage<MyAttendancePage, MyAttendanceViewModel>(s);
        AddPage<MyRoutePage, MyRouteViewModel>(s);
        AddPage<PendingUploadsPage, PendingUploadsViewModel>(s);
        AddPage<NotificationsPage, NotificationsViewModel>(s);
        AddPage<SettingsPage, SettingsViewModel>(s);
        AddPage<LeaveApplyPage, LeaveApplyViewModel>(s);
        AddPage<MyLeavePage, MyLeaveViewModel>(s);
        AddPage<LeaveApprovalsPage, LeaveApprovalsViewModel>(s);
        AddPage<SalarySlipVerifyPage, SalarySlipVerifyViewModel>(s);
        AddPage<SalarySlipListPage, SalarySlipListViewModel>(s);
        AddPage<InboxPage, InboxViewModel>(s);
        AddPage<BroadcastCreatePage, BroadcastCreateViewModel>(s);
        AddPage<BroadcastReportsPage, BroadcastReportsViewModel>(s);
        AddPage<TeamTrackingPage, TeamTrackingViewModel>(s);
        s.AddTransient<CameraCapturePage>();

        return builder.Build();
    }

    private static void AddPage<TPage, TViewModel>(IServiceCollection s) where TPage : Page where TViewModel : class
    {
        s.AddTransient<TPage>();
        s.AddTransient<TViewModel>();
    }
}
