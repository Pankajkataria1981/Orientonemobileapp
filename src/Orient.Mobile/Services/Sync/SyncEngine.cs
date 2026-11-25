using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Core;
using Orient.Mobile.Data;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services.Api;
using Orient.Mobile.Core.Enterprise;
using Orient.Mobile.Services.Enterprise;

namespace Orient.Mobile.Services.Sync;

public sealed record SyncSummary(bool Ran, bool Success, int Items, int Evidence, int Gps, string? Error, string? SkippedReason = null);

/// <summary>
/// Durable outbox synchronisation (ARCHITECTURE §6). One run at a time. Per item: metadata POST (idempotent on the
/// client GUID) → PUT every evidence id the server reports missing → ReceivedByServer only when nothing is missing.
/// Transient failures back off exponentially with jitter (30 s..15 min); 4xx failures are kept with their error.
/// Nothing unsynchronised is ever deleted.
/// </summary>
public sealed class SyncEngine
{
    /// <summary>Server-confirmed rows are kept locally this long for history screens, then pruned.</summary>
    public const int LocalRetentionDays = 30;
    /// <summary>Encrypted evidence copies are deleted this long after the server confirmed them.</summary>
    public const int LocalEvidenceRetentionDays = 7;
    private static readonly TimeSpan StatusPollInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(15);
    private const int MaxGpsBatchesPerRun = 25;

    private readonly LocalDatabase _db;
    private readonly ApiClient _api;
    private readonly AuthTokenStore _tokens;
    private readonly EvidenceStore _evidence;
    private readonly SettingsService _settings;
    private readonly SessionService _session;
    private readonly IDeviceSignalsService _signals;
    private readonly IPlatformPermissions _permissions;
    private readonly IBackgroundSyncScheduler _scheduler;
    private readonly AppState _state;
    private readonly SecureKeyStore _keys;
    private readonly ILogger<SyncEngine> _log;
    private readonly EnterpriseSync _enterprise;
    private readonly BackoffCalculator _backoff = new();
    private int? _serverAccessVersion;
    private readonly SemaphoreSlim _runLock = new(1, 1);
    private CancellationTokenSource? _timerCts;
    private bool _started;

    public event EventHandler<SyncSummary>? Completed;
    /// <summary>Raised when heartbeat says an app update exists.</summary>
    public event EventHandler? UpdateAvailable;

    public SyncEngine(LocalDatabase db, ApiClient api, AuthTokenStore tokens, EvidenceStore evidence, SettingsService settings,
        SessionService session, IDeviceSignalsService signals, IPlatformPermissions permissions, IBackgroundSyncScheduler scheduler,
        AppState state, SecureKeyStore keys, EnterpriseSync enterprise, ILogger<SyncEngine> log)
    {
        _enterprise = enterprise;
        _keys = keys;
        _db = db;
        _api = api;
        _tokens = tokens;
        _evidence = evidence;
        _settings = settings;
        _session = session;
        _signals = signals;
        _permissions = permissions;
        _scheduler = scheduler;
        _state = state;
        _log = log;
    }

    public bool IsRunning => _runLock.CurrentCount == 0;

    /// <summary>Wires the triggers: connectivity restored, periodic timer and the OS background job.</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
        Connectivity.Current.ConnectivityChanged += (_, e) =>
        {
            _state.IsOnline = e.NetworkAccess == NetworkAccess.Internet;
            if (e.NetworkAccess == NetworkAccess.Internet) Trigger("network");
        };
        RestartTimer();
        _settings.Changed += (_, _) => RestartTimer();
    }

    private void RestartTimer()
    {
        _timerCts?.Cancel();
        _timerCts = new CancellationTokenSource();
        var minutes = _settings.Current.SyncRetryIntervalMinutes;
        _scheduler.SchedulePeriodic(Math.Max(15, minutes)); // WorkManager minimum period is 15 minutes
        var token = _timerCts.Token;
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(minutes));
            try
            {
                while (await timer.WaitForNextTickAsync(token)) await RunAsync("timer", false, token);
            }
            catch (OperationCanceledException) { }
        }, token);
    }

    /// <summary>Fire-and-forget trigger (never throws).</summary>
    public void Trigger(string reason, bool force = false) => _ = Task.Run(async () =>
    {
        try { await RunAsync(reason, force, CancellationToken.None); }
        catch (Exception ex) { _log.LogError(ex, "Sync run failed ({Reason})", reason); }
    });

    /// <summary>Quick GPS-only upload requested by the tracking service after a new point (skipped if a run is active).</summary>
    public async Task TriggerGpsUploadAsync(CancellationToken ct)
    {
        if (Connectivity.Current.NetworkAccess != NetworkAccess.Internet || !await _runLock.WaitAsync(0, ct)) return;
        try
        {
            await _tokens.EnsureLoadedAsync();
            if (!_tokens.HasRefreshToken && !_tokens.AccessTokenFresh) return;
            await UploadGpsAsync(ct);
        }
        catch (ApiException ex) { _log.LogInformation("GPS upload deferred: {Err}", ex.Message); }
        finally
        {
            _runLock.Release();
            await _state.RefreshAsync();
        }
    }

    public async Task<SyncSummary> RunAsync(string trigger, bool force, CancellationToken ct)
    {
        if (!await _runLock.WaitAsync(0, ct)) return new SyncSummary(false, false, 0, 0, 0, null, "busy");
        var items = 0; var ev = 0; var gps = 0;
        string? error = null;
        var completed = false;
        try
        {
            _state.IsSyncing = true;
            if (Connectivity.Current.NetworkAccess != NetworkAccess.Internet)
                return new SyncSummary(false, false, 0, 0, 0, null, "offline");
            await _tokens.EnsureLoadedAsync();
            if (!_tokens.HasRefreshToken && !_tokens.AccessTokenFresh)
                return new SyncSummary(false, false, 0, 0, 0, null, "signed-out");

            // Order (design §9 / Module 9): connectivity (above) → permissions check → queued transactions →
            // security/audit events → broadcasts → access refresh.
            _serverAccessVersion = null;
            await _enterprise.CheckPermissionsAsync();
            (items, ev) = await UploadOutboxAsync(force, ct);
            gps = await UploadGpsAsync(ct);
            await _enterprise.UploadEventsAsync(force, ct);
            await _enterprise.PollBroadcastsAsync(ct);
            await PollStatusAsync(force, ct);
            await HeartbeatAsync(force, ct);
            await _enterprise.RefreshAccessAsync(_serverAccessVersion, ct);
            await CleanupAsync();

            await _db.SetStateTimeAsync(StateKeys.LastSuccessfulSyncUtc, DateTime.UtcNow);
            await _db.SetStateAsync(StateKeys.LastSyncError, "");
            completed = true;
            return new SyncSummary(true, true, items, ev, gps, null);
        }
        catch (ApiException ex)
        {
            error = ex.Message;
            _log.LogInformation("Sync stopped: {Error}", ex.ToString());
            await _db.SetStateAsync(StateKeys.LastSyncError, ex.Message);
            return new SyncSummary(true, false, items, ev, gps, ex.Message);
        }
        catch (OperationCanceledException)
        {
            return new SyncSummary(true, false, items, ev, gps, "cancelled");
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _log.LogError(ex, "Unexpected sync failure");
            await _db.SetStateAsync(StateKeys.LastSyncError, ex.Message);
            return new SyncSummary(true, false, items, ev, gps, ex.Message);
        }
        finally
        {
            try
            {
                var conn = await _db.GetAsync();
                await conn.InsertAsync(new SyncLog
                {
                    TimestampUtc = DateTime.UtcNow, Trigger = trigger, Success = error == null,
                    ItemsUploaded = items, EvidenceUploaded = ev, GpsUploaded = gps, Error = error
                });
            }
            catch (Exception ex) { _log.LogWarning(ex, "Could not write sync log"); }
            _state.IsSyncing = false;
            _runLock.Release();
            await _state.RefreshAsync();
            try { await _enterprise.AfterRunAsync(completed, _state.PendingTransactions, await _db.GetStateTimeAsync(StateKeys.LastSuccessfulSyncUtc)); }
            catch (Exception ex) { _log.LogWarning(ex, "Post-sync monitoring failed"); }
            Completed?.Invoke(this, new SyncSummary(true, error == null, items, ev, gps, error));
        }
    }

    // ------------------------------------------------------------------ outbox

    private async Task<(int Items, int Evidence)> UploadOutboxAsync(bool force, CancellationToken ct)
    {
        var conn = await _db.GetAsync();
        var now = DateTime.UtcNow;
        var open = (await conn.Table<OutboxItem>().ToListAsync())
            .Where(o => !OutboxStateMachine.IsServerConfirmed(o.Status))
            .OrderBy(o => o.Sequence).ToList();
        var blockedOwners = new HashSet<Guid>();
        int done = 0, evidenceCount = 0;

        foreach (var item in open)
        {
            ct.ThrowIfCancellationRequested();
            if (blockedOwners.Contains(item.OwnerId)) continue; // keep per-owner order (create → check-in → check-out)
            var due = force || (!item.PermanentError && item.NextAttemptUtc <= now);
            if (!due || !OutboxStateMachine.IsUploadable(item.Status))
            {
                blockedOwners.Add(item.OwnerId);
                continue;
            }
            var (complete, uploaded) = await ProcessItemAsync(conn, item, ct);
            evidenceCount += uploaded;
            if (complete) done++;
            else blockedOwners.Add(item.OwnerId);
        }
        return (done, evidenceCount);
    }

    private async Task<(bool Complete, int EvidenceUploaded)> ProcessItemAsync(SQLite.SQLiteAsyncConnection conn, OutboxItem item, CancellationToken ct)
    {
        item.Status = OutboxStateMachine.BeginUpload(item.Status);
        item.Attempts++;
        item.LastAttemptUtc = DateTime.UtcNow;
        await conn.UpdateAsync(item);
        var uploaded = 0;
        try
        {
            if (EnterpriseOperations.Is(item.Operation))
            {
                // Leave / broadcast operations: the module endpoint's answer is final (no verification poll).
                var remark = await _enterprise.SendOutboxItemAsync(item, ct);
                item.ServerReceivedUtc = DateTime.UtcNow;
                item.ServerRemarks = remark;
                item.LastError = null;
                item.LastErrorCode = null;
                item.PermanentError = false;
                item.Status = OutboxStateMachine.AfterAttempt(SyncStatus.Uploading, UploadOutcome.Complete);
                item.NextAttemptUtc = DateTime.UtcNow;
                await conn.UpdateAsync(item);
                return (true, 0);
            }
            var result = await _api.PostJsonAsync<SubmitResult>(RouteFor(item), item.PayloadJson, ct);
            var missing = result?.MissingEvidenceIds ?? Array.Empty<Guid>();
            var allEvidenceUploaded = true;
            foreach (var evidenceId in missing)
            {
                var ev = await conn.FindAsync<LocalEvidence>(evidenceId);
                if (ev == null || !File.Exists(ev.EncryptedPath))
                    throw new ApiException(ApiErrorKind.Validation, LocalizationManager.T("Sync_EvidenceMissingLocally"), code: ErrorCodes.EvidenceUnknown);
                var plain = await _evidence.ReadPlainAsync(ev);
                var meta = new EvidenceUploadMetadata { OwnerType = ev.OwnerType, OwnerId = ev.OwnerId, Kind = ev.Kind, Sha256 = ev.Sha256, CapturedUtc = ev.CapturedUtc };
                ev.UploadAttempts++;
                try
                {
                    var r = await _api.UploadEvidenceAsync(ev.EvidenceId, meta, plain, ev.ContentType, ct);
                    ev.Uploaded = true;
                    ev.UploadedUtc = DateTime.UtcNow;
                    ev.LastError = null;
                    uploaded++;
                }
                catch (ApiException ex)
                {
                    ev.LastError = ex.Message;
                    allEvidenceUploaded = false;
                    await conn.UpdateAsync(ev);
                    throw;
                }
                finally
                {
                    Array.Clear(plain);
                }
                await conn.UpdateAsync(ev);
            }

            item.ServerReceivedUtc = result?.ServerReceivedUtc ?? DateTime.UtcNow;
            item.ServerStatus = result?.Status;
            item.LastError = result?.Warnings is { Count: > 0 } w ? string.Join(", ", w) : null;
            item.LastErrorCode = null;
            item.PermanentError = false;
            item.Status = OutboxStateMachine.AfterAttempt(SyncStatus.Uploading,
                allEvidenceUploaded ? UploadOutcome.Complete : UploadOutcome.PartiallyAccepted, result?.Status);
            item.NextAttemptUtc = DateTime.UtcNow;
            await conn.UpdateAsync(item);
            await UpdateOwnerDisplayAsync(conn, item.OwnerType, item.OwnerId);
            return (allEvidenceUploaded, uploaded);
        }
        catch (ApiException ex) when (ex.Kind is ApiErrorKind.NotSignedIn or ApiErrorKind.Unauthorized or ApiErrorKind.DeviceRevoked or ApiErrorKind.Certificate)
        {
            // Not the item's fault: put it back and stop the run.
            item.Status = SyncStatus.PendingUpload;
            item.Attempts = Math.Max(0, item.Attempts - 1);
            item.LastError = ex.Message;
            await conn.UpdateAsync(item);
            throw;
        }
        catch (ApiException ex)
        {
            item.Status = OutboxStateMachine.AfterAttempt(SyncStatus.Uploading, ex.IsTransient ? UploadOutcome.TransientFailure : UploadOutcome.PermanentFailure);
            item.LastError = ex.Message;
            item.LastErrorCode = ex.Code;
            item.PermanentError = !ex.IsTransient;
            item.NextAttemptUtc = ex.IsTransient ? _backoff.NextAttemptUtc(item.Attempts, DateTime.UtcNow) : DateTime.MaxValue;
            await conn.UpdateAsync(item);
            await UpdateOwnerDisplayAsync(conn, item.OwnerType, item.OwnerId);
            if (ex.IsTransient && ex.Kind is ApiErrorKind.Network or ApiErrorKind.Timeout or ApiErrorKind.DatabaseUnavailable)
                throw; // server unreachable: no point trying the remaining items now
            return (false, uploaded);
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Security.Cryptography.CryptographicException or IOException)
        {
            item.Status = SyncStatus.UploadError;
            item.LastError = ex.Message;
            item.PermanentError = true;
            item.NextAttemptUtc = DateTime.MaxValue;
            await conn.UpdateAsync(item);
            await UpdateOwnerDisplayAsync(conn, item.OwnerType, item.OwnerId);
            return (false, uploaded);
        }
    }

    private static string RouteFor(OutboxItem item)
    {
        var visitId = item.OwnerId.ToString();
        return item.Operation switch
        {
            OutboxOperations.AttendanceSubmit => ApiRoutes.Attendance.Mark,
            OutboxOperations.DutyStart => ApiRoutes.Duty.Start,
            OutboxOperations.DutyEnd => ApiRoutes.Duty.End,
            OutboxOperations.VisitCreate => ApiRoutes.Visits.Create,
            OutboxOperations.VisitCheckIn => ApiRoutes.Visits.CheckIn.Replace("{visitId}", visitId),
            OutboxOperations.VisitActivity => ApiRoutes.Visits.Activity.Replace("{visitId}", visitId),
            OutboxOperations.VisitCheckOut => ApiRoutes.Visits.CheckOut.Replace("{visitId}", visitId),
            OutboxOperations.FuelSubmit => ApiRoutes.Fuel.Create,
            OutboxOperations.FuelAttachReceipt => ApiRoutes.Fuel.AttachReceipt.Replace("{id}", item.OwnerId.ToString()),
            _ => throw new ApiException(ApiErrorKind.Validation, $"Unknown operation {item.Operation}")
        };
    }

    /// <summary>The display row shows the least-advanced state over all outbox items of the owner.</summary>
    private static async Task UpdateOwnerDisplayAsync(SQLite.SQLiteAsyncConnection conn, OwnerType type, Guid ownerId)
    {
        var items = await conn.Table<OutboxItem>().Where(o => o.OwnerId == ownerId).ToListAsync();
        if (items.Count == 0) return;
        var unconfirmed = items.Where(i => !OutboxStateMachine.IsServerConfirmed(i.Status)).ToList();
        var status = unconfirmed.Count > 0
            ? (unconfirmed.Any(i => i.Status == SyncStatus.UploadError) ? SyncStatus.UploadError : SyncStatus.PendingUpload)
            : items.OrderByDescending(i => i.Sequence).First().Status;
        var risk = items.Where(i => i.Risk.HasValue).Select(i => i.Risk).LastOrDefault();
        switch (type)
        {
            case OwnerType.Attendance:
                var a = await conn.FindAsync<LocalAttendance>(ownerId);
                if (a != null) { a.SyncStatus = status; a.Risk = risk ?? a.Risk; await conn.UpdateAsync(a); }
                break;
            case OwnerType.DutySession:
                var d = await conn.FindAsync<LocalDutySession>(ownerId);
                if (d != null) { d.SyncStatus = status; await conn.UpdateAsync(d); }
                break;
            case OwnerType.Visit:
                var v = await conn.FindAsync<LocalVisit>(ownerId);
                if (v != null) { v.SyncStatus = status; v.Risk = risk ?? v.Risk; await conn.UpdateAsync(v); }
                break;
            case OwnerType.Fuel:
                var f = await conn.FindAsync<LocalFuel>(ownerId);
                if (f != null) { f.SyncStatus = status; f.Risk = risk ?? f.Risk; await conn.UpdateAsync(f); }
                break;
        }
    }

    // ------------------------------------------------------------------ GPS

    private async Task<int> UploadGpsAsync(CancellationToken ct)
    {
        var conn = await _db.GetAsync();
        var batchSize = _settings.Current.GpsBatchSize;
        var total = 0;
        // Points of a duty session whose DutyStart has not reached the server yet wait (keeps server-side FK/validation happy).
        var pendingDuties = (await conn.Table<OutboxItem>().Where(o => o.OwnerType == OwnerType.DutySession).ToListAsync())
            .Where(o => o.Operation == OutboxOperations.DutyStart && !OutboxStateMachine.IsServerConfirmed(o.Status))
            .Select(o => o.OwnerId).ToHashSet();
        for (var i = 0; i < MaxGpsBatchesPerRun; i++)
        {
            var candidates = await conn.Table<LocalGpsPoint>().Where(g => !g.Synced && !g.Rejected)
                .OrderBy(g => g.DeviceCaptureTimeUtc).Take(batchSize * 4).ToListAsync();
            var rows = candidates.Where(g => g.DutySessionId == null || !pendingDuties.Contains(g.DutySessionId.Value)).Take(batchSize).ToList();
            if (rows.Count == 0) break;

            // Re-use the batch id of a previously failed attempt for the same rows (idempotent retry).
            var existing = rows.Select(r => r.UploadBatchId).Distinct().ToList();
            var batchId = existing.Count == 1 && existing[0].HasValue ? existing[0]!.Value : Guid.NewGuid();
            if (existing.Count != 1 || !existing[0].HasValue)
            {
                foreach (var r in rows) r.UploadBatchId = batchId;
                await conn.UpdateAllAsync(rows);
            }

            var request = new GpsBatchRequest { BatchId = batchId, Points = rows.Select(ToDto).ToList() };
            var resp = await _api.PostAsync<GpsBatchRequest, GpsBatchResponse>(ApiRoutes.Tracking.GpsBatch, request,
                ct: ct, idempotencyKey: batchId.ToString());
            var accepted = new HashSet<Guid>(resp?.AcceptedIds ?? Array.Empty<Guid>());
            var rejected = new HashSet<Guid>(resp?.RejectedIds ?? Array.Empty<Guid>());
            var changed = new List<LocalGpsPoint>();
            foreach (var r in rows)
            {
                if (accepted.Contains(r.GpsEventId)) { r.Synced = true; changed.Add(r); }
                else if (rejected.Contains(r.GpsEventId)) { r.Rejected = true; changed.Add(r); }
                else { r.UploadBatchId = null; changed.Add(r); } // neither: retry in a new batch later
            }
            await conn.UpdateAllAsync(changed);
            total += accepted.Count;
            if (accepted.Count == 0) break; // avoid a tight loop if the server accepts nothing
        }
        return total;
    }

    private static GpsPointDto ToDto(LocalGpsPoint p) => new()
    {
        GpsEventId = p.GpsEventId,
        DutySessionId = p.DutySessionId,
        EventType = p.EventType,
        Latitude = p.Latitude,
        Longitude = p.Longitude,
        AccuracyMeters = p.AccuracyMeters,
        SpeedMps = p.SpeedMps,
        HeadingDegrees = p.HeadingDegrees,
        AltitudeMeters = p.AltitudeMeters,
        DeviceCaptureTimeUtc = p.DeviceCaptureTimeUtc,
        FixTimeUtc = p.FixTimeUtc,
        BatteryPercent = p.BatteryPercent,
        IsCharging = p.IsCharging,
        Provider = p.Provider,
        MockLocationSignal = p.MockLocationSignal,
        TrackingSettingsVersion = p.TrackingSettingsVersion
    };

    // ------------------------------------------------------------------ status poll

    private async Task PollStatusAsync(bool force, CancellationToken ct)
    {
        var last = await _db.GetStateTimeAsync(StateKeys.LastStatusPollUtc);
        if (!force && last.HasValue && DateTime.UtcNow - last.Value < StatusPollInterval) return;
        var conn = await _db.GetAsync();
        var candidates = (await conn.Table<OutboxItem>().ToListAsync())
            .Where(o => OutboxStateMachine.NeedsStatusPoll(o.Status) && !EnterpriseOperations.Is(o.Operation))
            .GroupBy(o => (o.OwnerType, o.OwnerId)).Select(g => g.OrderByDescending(x => x.Sequence).First())
            .Take(200).ToList();
        if (candidates.Count > 0 || force)
        {
            var resp = await _api.PostAsync<SyncStatusRequest, SyncStatusResponse>(ApiRoutes.Sync.Status, new SyncStatusRequest
            {
                Items = candidates.Select(c => new SyncStatusQuery { OwnerType = c.OwnerType, Id = c.OwnerId }).ToList()
            }, ct: ct);
            if (resp != null)
            {
                foreach (var s in resp.Items)
                {
                    var items = await conn.Table<OutboxItem>().Where(o => o.OwnerId == s.Id).ToListAsync();
                    foreach (var item in items.Where(i => OutboxStateMachine.IsServerConfirmed(i.Status)))
                    {
                        item.Status = OutboxStateMachine.ApplyStatusPoll(item.Status, s.Exists, s.Status, s.MissingEvidenceIds.Count > 0);
                        item.ServerStatus = s.Status;
                        item.Risk = s.Risk;
                        item.ServerRemarks = s.ReviewerRemarks;
                        if (item.Status == SyncStatus.PendingUpload) item.NextAttemptUtc = DateTime.UtcNow;
                        await conn.UpdateAsync(item);
                    }
                    await UpdateOwnerDisplayAsync(conn, s.OwnerType, s.Id);
                }
                if (resp.ServerTimeUtc > DateTime.MinValue) await _session.UpdateServerClockAsync(resp.ServerTimeUtc);
                if (_settings.IsOutdated(resp.SettingsVersion)) await _settings.RefreshAsync(ct);
                _serverAccessVersion = resp.AccessVersion ?? _serverAccessVersion;
            }
        }
        await _db.SetStateTimeAsync(StateKeys.LastStatusPollUtc, DateTime.UtcNow);
    }

    // ------------------------------------------------------------------ heartbeat

    private async Task HeartbeatAsync(bool force, CancellationToken ct)
    {
        var last = await _db.GetStateTimeAsync(StateKeys.LastHeartbeatUtc);
        if (!force && last.HasValue && DateTime.UtcNow - last.Value < HeartbeatInterval) return;
        await _state.RefreshAsync();
        var perms = _permissions.Get();
        var req = new DeviceHeartbeatRequest
        {
            DeviceId = await _keys.GetDeviceIdAsync(),
            DeviceTimeUtc = DateTime.UtcNow,
            PendingTransactions = _state.PendingTransactions,
            PendingGpsPoints = _state.PendingGpsPoints,
            PendingEvidence = _state.PendingEvidence,
            LocalStorageBytes = LocalDatabase.DatabaseSizeBytes() + EvidenceStore.FolderSizeBytes(),
            LastSuccessfulSyncUtc = await _db.GetStateTimeAsync(StateKeys.LastSuccessfulSyncUtc),
            LastSyncError = await _db.GetStateAsync(StateKeys.LastSyncError),
            LocationPermissionGranted = perms.FineLocation,
            BackgroundLocationGranted = perms.BackgroundLocation,
            LocationServicesEnabled = perms.LocationServicesOn,
            BatteryOptimizationIgnored = perms.IgnoringBatteryOptimizations,
            Signals = _signals.Collect(),
            AppVersion = ApiClient.AppVersionHeaderValue
        };
        var resp = await _api.PostAsync<DeviceHeartbeatRequest, DeviceHeartbeatResponse>(ApiRoutes.Sync.Heartbeat, req, ct: ct);
        await _db.SetStateTimeAsync(StateKeys.LastHeartbeatUtc, DateTime.UtcNow);
        if (resp == null) return;
        if (resp.ServerTimeUtc > DateTime.MinValue) await _session.UpdateServerClockAsync(resp.ServerTimeUtc);
        _serverAccessVersion = resp.AccessVersion ?? _serverAccessVersion;
        if (resp.ForceLogout || resp.DeviceStatus is DeviceStatus.Revoked or DeviceStatus.Blocked)
        {
            await _session.ForceSignOutAsync(resp.DeviceStatus == DeviceStatus.Revoked ? ErrorCodes.DeviceRevoked : "ServerForced");
            return;
        }
        if (_settings.IsOutdated(resp.SettingsVersion)) await _settings.RefreshAsync(ct);
        if (resp.UpdateAvailable) UpdateAvailable?.Invoke(this, EventArgs.Empty);
    }

    // ------------------------------------------------------------------ cleanup

    /// <summary>Prunes only server-confirmed data older than local retention. Warns (never deletes) when storage is high.</summary>
    private async Task CleanupAsync()
    {
        var conn = await _db.GetAsync();
        var now = DateTime.UtcNow;
        var items = await conn.Table<OutboxItem>().ToListAsync();
        // Enterprise operations end at ReceivedByServer (their endpoint's answer is final), so they are pruned from there.
        var prunable = items.Where(i => (OutboxStateMachine.IsFinal(i.Status) || EnterpriseOperations.Is(i.Operation))
                                        && OutboxStateMachine.CanPrune(i.Status, i.CreatedUtc, now, LocalRetentionDays)).ToList();
        foreach (var i in prunable) await conn.DeleteAsync<OutboxItem>(i.Id);

        // Evidence copies: delete file once uploaded and owner confirmed for a while; keep the row (hash) for history.
        var confirmedOwners = items.Where(i => OutboxStateMachine.IsServerConfirmed(i.Status)).Select(i => i.OwnerId).ToHashSet();
        var unconfirmedOwners = items.Where(i => !OutboxStateMachine.IsServerConfirmed(i.Status)).Select(i => i.OwnerId).ToHashSet();
        var evidence = await conn.Table<LocalEvidence>().Where(e => e.Uploaded).ToListAsync();
        foreach (var e in evidence.Where(e => e.UploadedUtc < now.AddDays(-LocalEvidenceRetentionDays)
                                              && confirmedOwners.Contains(e.OwnerId) && !unconfirmedOwners.Contains(e.OwnerId)))
        {
            EvidenceStore.Discard(e);
        }

        var gpsCutoff = now.AddDays(-LocalRetentionDays);
        await conn.ExecuteAsync("DELETE FROM LocalGpsPoint WHERE Synced = 1 AND DeviceCaptureTimeUtc < ?", gpsCutoff.Ticks);
        await conn.ExecuteAsync("DELETE FROM SyncLog WHERE TimestampUtc < ?", gpsCutoff.Ticks);

        var maxMb = _settings.Current.GetInt(SettingKeys.MaximumOfflineStorageMB, 64, 100_000);
        var used = LocalDatabase.DatabaseSizeBytes() + EvidenceStore.FolderSizeBytes();
        _state.StorageWarning = used > maxMb * 1024L * 1024L * 0.9;
    }

    /// <summary>Manual "Retry now" for one item (also clears a permanent error so the user can re-send after a fix).</summary>
    public async Task RetryItemAsync(Guid outboxId)
    {
        var conn = await _db.GetAsync();
        var item = await conn.FindAsync<OutboxItem>(outboxId);
        if (item == null || OutboxStateMachine.IsServerConfirmed(item.Status)) return;
        if (item.Status == SyncStatus.Uploading) return;
        item.Status = SyncStatus.PendingUpload;
        item.PermanentError = false;
        item.NextAttemptUtc = DateTime.UtcNow;
        await conn.UpdateAsync(item);
        Trigger("retry-item");
    }

}
