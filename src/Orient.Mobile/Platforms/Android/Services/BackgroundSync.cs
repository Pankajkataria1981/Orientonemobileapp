using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Runtime;
using AndroidX.Work;
using Microsoft.Extensions.Logging;
using Orient.Mobile.Services;
using Orient.Mobile.Services.Business;
using Orient.Mobile.Services.Sync;

namespace Orient.Mobile.Droid;

/// <summary>
/// WorkManager periodic job: attempts a sync while the app is closed. The OS decides the exact time
/// (minimum 15 minutes, deferred in Doze / by OEM battery managers); network connectivity is required.
/// </summary>
[Register("com.orientfashions.fieldforce.SyncWorker")]
public sealed class SyncWorker : Worker
{
    public SyncWorker(Context context, WorkerParameters workerParams) : base(context, workerParams) { }

    public override Result DoWork()
    {
        try
        {
            var services = IPlatformApplication.Current?.Services;
            var sync = services?.GetService<SyncEngine>();
            if (sync == null) return Result.InvokeSuccess()!;
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(8)); // WorkManager stops workers at 10 min
            var summary = sync.RunAsync("background-job", false, cts.Token).GetAwaiter().GetResult();
            // Also make sure tracking state is consistent (e.g. duty window expired while the app was closed).
            // Starting a location FGS from a background job is not allowed on Android 12+, so only the window is enforced here.
            services!.GetService<DutyService>()?.EnsureTrackingStateAsync(allowStart: false).GetAwaiter().GetResult();
            return summary.Ran && !summary.Success && summary.Error != null ? Result.InvokeRetry()! : Result.InvokeSuccess()!;
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("OrientSync", ex.ToString());
            return Result.InvokeRetry()!;
        }
    }
}

public sealed class WorkManagerSyncScheduler : IBackgroundSyncScheduler
{
    private const string UniqueName = "orient-periodic-sync";
    private readonly ILogger<WorkManagerSyncScheduler> _log;

    public WorkManagerSyncScheduler(ILogger<WorkManagerSyncScheduler> log) => _log = log;

    public void SchedulePeriodic(int intervalMinutes)
    {
        try
        {
            var constraints = new Constraints.Builder().SetRequiredNetworkType(NetworkType.Connected!).Build();
            var request = new PeriodicWorkRequest.Builder(typeof(SyncWorker), TimeSpan.FromMinutes(Math.Max(15, intervalMinutes)))
                .SetConstraints(constraints)
                .SetBackoffCriteria(BackoffPolicy.Exponential!, TimeSpan.FromSeconds(30))
                .Build();
            WorkManager.GetInstance(Android.App.Application.Context)
                .EnqueueUniquePeriodicWork(UniqueName, ExistingPeriodicWorkPolicy.Update!, (PeriodicWorkRequest)request);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Could not schedule background sync: {Err}", ex.Message);
        }
    }

    public void Cancel()
    {
        try { WorkManager.GetInstance(Android.App.Application.Context).CancelUniqueWork(UniqueName); }
        catch (Exception) { }
    }
}

/// <summary>
/// After reboot / app update: if a duty session is still active, restart tracking.
/// Android 10+ only allows a location FGS from the background if "Allow all the time" was granted; on Android 14+
/// the FGS-type rules apply as well. If the OS refuses, a diagnostic is recorded and tracking resumes when the
/// employee opens the app.
/// </summary>
[BroadcastReceiver(Name = "com.orientfashions.fieldforce.BootReceiver", Enabled = true, Exported = true)]
[IntentFilter(new[] { Intent.ActionBootCompleted, Intent.ActionMyPackageReplaced })]
public sealed class BootReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent?.Action is not (Intent.ActionBootCompleted or Intent.ActionMyPackageReplaced)) return;
        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                var services = IPlatformApplication.Current?.Services;
                if (services == null) return;
                var duty = services.GetRequiredService<DutyService>();
                var active = await duty.GetActiveAsync();
                if (active != null)
                {
                    var tracking = services.GetRequiredService<ITrackingController>();
                    if (!tracking.Start(active.DutySessionId, out var err))
                        await services.GetRequiredService<TrackingRecorder>().RecordDiagnosticAsync(Orient.Domain.TrackingEventType.PermissionDenied, active.DutySessionId);
                }
                var settings = await services.GetRequiredService<SettingsService>().GetAsync();
                services.GetRequiredService<IBackgroundSyncScheduler>().SchedulePeriodic(settings.SyncRetryIntervalMinutes);
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn("OrientBoot", ex.ToString());
            }
            finally
            {
                pending?.Finish();
            }
        });
    }
}
