using Microsoft.Extensions.Logging;
using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Core;
using Orient.Mobile.Data;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services.Sync;

namespace Orient.Mobile.Services.Business;

public sealed record DutyResult(bool Ok, string? Message, Guid? DutySessionId = null);

/// <summary>Start/End duty. Tracking (foreground service) runs only while a duty session is active.</summary>
public sealed class DutyService
{
    public const string EndReasonEmployee = "Employee";
    public const string EndReasonWindowExpired = "DutyWindowExpired";
    public const string EndReasonLogout = "Logout";
    public const string EndReasonServerForced = "ServerForced";

    private readonly LocalDatabase _db;
    private readonly OutboxWriter _outbox;
    private readonly EvidenceStore _evidence;
    private readonly SettingsService _settings;
    private readonly ITrackingController _tracking;
    private readonly TrackingRecorder _recorder;
    private readonly SyncEngine _sync;
    private readonly AppState _state;
    private readonly ILogger<DutyService> _log;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public DutyService(LocalDatabase db, OutboxWriter outbox, EvidenceStore evidence, SettingsService settings, ITrackingController tracking,
        TrackingRecorder recorder, SyncEngine sync, AppState state, ILogger<DutyService> log)
    {
        _db = db;
        _outbox = outbox;
        _evidence = evidence;
        _settings = settings;
        _tracking = tracking;
        _recorder = recorder;
        _sync = sync;
        _state = state;
        _log = log;
    }

    public async Task<LocalDutySession?> GetActiveAsync()
    {
        var conn = await _db.GetAsync();
        return await conn.Table<LocalDutySession>().Where(d => d.Status == DutyStatus.Active).FirstOrDefaultAsync();
    }

    public async Task<DutyResult> StartAsync(FieldContext ctx, CaptureResult? selfie = null)
    {
        await _lock.WaitAsync();
        try
        {
            var settings = await _settings.GetAsync();
            if (!settings.GetBool(SettingKeys.GPSTrackingEnabled))
                return new DutyResult(false, LocalizationManager.T("Duty_TrackingDisabled"));
            if (await GetActiveAsync() is { } active)
                return new DutyResult(false, LocalizationManager.T("Duty_AlreadyActive"), active.DutySessionId);

            var window = DutyWindow.Parse(settings.GetString(SettingKeys.TrackingDutyStartLocal), settings.GetString(SettingKeys.TrackingDutyEndLocal));
            var nowLocal = TimeZoneHelper.ToLocal(DateTime.UtcNow, settings.GetString(SettingKeys.TimeZoneId));
            if (!window.Contains(nowLocal))
                return new DutyResult(false, LocalizationManager.F("Duty_OutsideWindow", settings.GetString(SettingKeys.TrackingDutyStartLocal), settings.GetString(SettingKeys.TrackingDutyEndLocal)));

            var id = Guid.NewGuid();
            var now = DateTime.UtcNow;
            var interval = settings.GpsIntervalSeconds;
            var session = new LocalDutySession
            {
                DutySessionId = id, StartUtc = now, Status = DutyStatus.Active, TrackingIntervalSeconds = interval,
                SettingsVersion = settings.Version, SyncStatus = SyncStatus.PendingUpload
            };
            var evidenceRows = new List<LocalEvidence>();
            var evidenceRefs = new List<EvidenceRef>();
            if (selfie != null)
            {
                var (r, row) = await _evidence.PrepareAsync(selfie.Jpeg, OwnerType.DutySession, id, EvidenceKind.DutyStartSelfie, "image/jpeg",
                    selfie.CapturedUtc, selfie.Quality, selfie.FacesDetected, selfie.LivenessPassed);
                evidenceRefs.Add(r);
                evidenceRows.Add(row);
            }
            var request = new DutyStartRequest
            {
                Evidence = evidenceRefs,
                DutySessionId = id, DeviceStartTimeUtc = now, Location = ctx.Fix, Signals = ctx.Signals,
                SettingsVersion = settings.Version, TrackingIntervalSeconds = interval,
                CapturedOffline = Connectivity.Current.NetworkAccess != NetworkAccess.Internet
            };
            await _outbox.EnqueueAsync(OutboxOperations.DutyStart, OwnerType.DutySession, id, request,
                LocalizationManager.T("Duty_Start"), evidenceRows, tx => tx.Insert(session));
            if (ctx.Fix != null) await _recorder.RecordFixAsync(ctx.Fix, id);

            string? warning = null;
            if (!_tracking.Start(id, out var err))
            {
                warning = LocalizationManager.T("Duty_TrackingStartFailed") + (err == null ? "" : $" ({err})");
                await _recorder.RecordDiagnosticAsync(TrackingEventType.PermissionDenied, id);
            }
            await _state.RefreshAsync();
            _sync.Trigger("duty-start");
            return new DutyResult(true, warning, id);
        }
        finally { _lock.Release(); }
    }

    public async Task<DutyResult> EndAsync(string reason, FieldContext? ctx)
    {
        await _lock.WaitAsync();
        try
        {
            var active = await GetActiveAsync();
            if (active == null) return new DutyResult(false, LocalizationManager.T("Duty_NotActive"));
            var now = DateTime.UtcNow;
            active.Status = reason == EndReasonEmployee || reason == EndReasonLogout ? DutyStatus.Ended : DutyStatus.AutoClosed;
            active.EndUtc = now;
            active.EndReason = reason;
            var request = new DutyEndRequest
            {
                DutySessionId = active.DutySessionId, DeviceEndTimeUtc = now, Location = ctx?.Fix, EndReason = reason,
                CapturedOffline = Connectivity.Current.NetworkAccess != NetworkAccess.Internet
            };
            if (ctx?.Fix != null) await _recorder.RecordFixAsync(ctx.Fix, active.DutySessionId);
            await _recorder.RecordDiagnosticAsync(TrackingEventType.ServiceStopped, active.DutySessionId);
            await _outbox.EnqueueAsync(OutboxOperations.DutyEnd, OwnerType.DutySession, active.DutySessionId, request,
                LocalizationManager.T("Duty_End"), alsoInTransaction: tx => tx.Update(active));
            // On logout, stop entirely (no employee context). Otherwise drop to off-duty safety tracking (the service
            // itself decides whether that mode is enabled in settings, and stops if not).
            if (reason == EndReasonLogout) _tracking.Stop();
            else _tracking.StartSecurity(out _);
            await _state.RefreshAsync();
            _sync.Trigger("duty-end");
            return new DutyResult(true, null, active.DutySessionId);
        }
        finally { _lock.Release(); }
    }

    /// <summary>
    /// At app start/resume: if a duty is active but the service is not running (killed by the OS / reboot without
    /// background permission), restart it — or auto-end if the window has expired.
    /// </summary>
    public async Task EnsureTrackingStateAsync(bool allowStart = true)
    {
        var active = await GetActiveAsync();
        if (active == null)
        {
            // No duty: keep off-duty safety tracking running (the service stops itself if that mode is disabled in
            // settings). Never force-start from a background caller (allowStart: false) — the OS forbids it.
            if (allowStart) _tracking.StartSecurity(out _);
            return;
        }
        if (await _recorder.DutyWindowExpiredAsync(active.DutySessionId))
        {
            await EndAsync(EndReasonWindowExpired, null);
            return;
        }
        if (allowStart && !_tracking.IsRunning && !_tracking.Start(active.DutySessionId, out var err))
            _log.LogWarning("Could not restart tracking: {Err}", err);
    }
}
