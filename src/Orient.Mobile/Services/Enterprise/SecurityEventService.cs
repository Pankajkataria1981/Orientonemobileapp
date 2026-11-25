using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Core;
using Orient.Mobile.Core.Enterprise;
using Orient.Mobile.Data;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services.Api;

namespace Orient.Mobile.Services.Enterprise;

/// <summary>
/// Durable queue for device-side connectivity / GPS-integrity / device-indicator events (POST security/device-events)
/// and audit events (POST security/audit-events). Every event has a device-generated EventId (idempotency key) and the
/// device time. Uploaded in batches on sync; per-id outcome: accepted/duplicate ⇒ synced, rejected ⇒ kept and shown in
/// Pending Uploads with the reason. Nothing is dropped; synced rows are pruned after a week.
/// Never contains passwords, tokens, PINs, biometric data, salary slip or medical document contents.
/// </summary>
public sealed class SecurityEventService
{
    public const int BatchSize = 100;
    private static readonly TimeSpan SyncedRetention = TimeSpan.FromDays(7);

    private readonly LocalDatabase _db;
    private readonly ApiClient _api;
    private readonly IDeviceSignalsService _signals;
    private readonly ILogger<SecurityEventService> _log;
    private readonly BackoffCalculator _backoff = new();

    public SecurityEventService(LocalDatabase db, ApiClient api, IDeviceSignalsService signals, ILogger<SecurityEventService> log)
    {
        _db = db;
        _api = api;
        _signals = signals;
        _log = log;
    }

    public event EventHandler? QueueChanged;

    private static bool Offline => Connectivity.Current.NetworkAccess != NetworkAccess.Internet;

    // ------------------------------------------------------------------ enqueue

    public Task EnqueueConnectivityAsync(ConnectivityChange c, int? pendingCount, Guid? dutySessionId)
    {
        var dto = new ConnectivityEventDto
        {
            EventId = Guid.NewGuid(), EventType = c.EventType, DutySessionId = dutySessionId, DeviceTimeUtc = DateTime.UtcNow,
            NetworkType = c.NetworkType, InternetAvailable = c.InternetAvailable, SyncPendingCount = pendingCount, Diagnostic = c.Diagnostic,
            BatteryPercent = _signals.GetBattery().Percent, AppVersion = ApiClient.AppVersionHeaderValue
        };
        return InsertAsync(dto.EventId, SecurityEventKinds.Connectivity, dto, ConnectivityTracker.DisplayText(c.EventType));
    }

    public Task EnqueueGpsAsync(GpsIntegrityChange c, Guid? dutySessionId)
    {
        var dto = new GpsIntegrityEventDto
        {
            EventId = Guid.NewGuid(), EventType = c.EventType, Cause = c.Cause, DutySessionId = dutySessionId, DeviceTimeUtc = DateTime.UtcNow,
            // Coordinates only from a real fix (the monitor never fabricates them).
            Latitude = c.Latitude, Longitude = c.Longitude, AccuracyMeters = c.AccuracyMeters,
            RiskLevel = c.IsLoss ? LocationIntegrityRisk.Uncertain : null,
            ReasonCodes = c.ReasonCodes is { Length: > 200 } r ? r[..200] : c.ReasonCodes,
            BatteryPercent = _signals.GetBattery().Percent, AppVersion = ApiClient.AppVersionHeaderValue
        };
        return InsertAsync(dto.EventId, SecurityEventKinds.GpsIntegrity, dto, c.EventType);
    }

    public Task EnqueueDeviceAsync(DeviceIndicator indicator, Guid? dutySessionId)
    {
        var dto = new DeviceSecurityEventDto
        {
            EventId = Guid.NewGuid(), EventType = indicator.EventType, Details = indicator.Details, Severity = indicator.Severity,
            DutySessionId = dutySessionId, DeviceTimeUtc = DateTime.UtcNow,
            BatteryPercent = _signals.GetBattery().Percent, AppVersion = ApiClient.AppVersionHeaderValue
        };
        return InsertAsync(dto.EventId, SecurityEventKinds.Device, dto, indicator.EventType);
    }

    /// <summary>Device-side audit event (AppAuditEvent). Never pass secrets or document contents in metadata.</summary>
    public async Task AuditAsync(string module, string action, string? entityType = null, string? entityId = null,
        string result = AuditEventResult.Success, AuditEventSeverity severity = AuditEventSeverity.Info,
        string category = AuditEventCategory.Business, IReadOnlyDictionary<string, string?>? metadata = null, GeoFix? fix = null)
    {
        try
        {
            var dto = new AuditEventDto
            {
                EventId = Guid.NewGuid(), ModuleName = module, ActionName = action, EntityType = entityType, EntityId = entityId,
                EventCategory = category, EventSeverity = severity, EventResult = result, DeviceEventTimeUtc = DateTime.UtcNow,
                OfflineEventFlag = Offline,
                Latitude = fix?.Latitude, Longitude = fix?.Longitude, AccuracyMeters = fix?.AccuracyMeters,
                AdditionalMetadata = metadata is { Count: > 0 } ? JsonSerializer.Serialize(metadata, ApiClient.Json) : null,
                AppVersion = ApiClient.AppVersionHeaderValue,
                OsVersion = "Android " + DeviceInfo.Current.VersionString
            };
            await InsertAsync(dto.EventId, SecurityEventKinds.Audit, dto, $"{module}.{action}");
        }
        catch (Exception ex)
        {
            // Auditing must never break the business action that triggered it.
            _log.LogWarning(ex, "Could not queue audit event {Module}.{Action}", module, action);
        }
    }

    private async Task InsertAsync<T>(Guid id, string kind, T payload, string display)
    {
        var conn = await _db.GetAsync();
        await conn.InsertAsync(new LocalSecurityEvent
        {
            EventId = id, Kind = kind, PayloadJson = JsonSerializer.Serialize(payload, ApiClient.Json), Status = QueuedEventStatus.Pending,
            CreatedUtc = DateTime.UtcNow, NextAttemptUtc = DateTime.UtcNow, DisplayText = display
        });
        QueueChanged?.Invoke(this, EventArgs.Empty);
    }

    // ------------------------------------------------------------------ upload

    /// <summary>Uploads due events in batches. Network failures stop the run (rethrown); 4xx answers are kept as rejected.</summary>
    public async Task<int> UploadAsync(bool force, CancellationToken ct)
    {
        var conn = await _db.GetAsync();
        var now = DateTime.UtcNow;
        var due = (await conn.Table<LocalSecurityEvent>().Where(e => e.Status == QueuedEventStatus.Pending).OrderBy(e => e.CreatedUtc).ToListAsync())
            .Where(e => force || e.NextAttemptUtc <= now).ToList();
        if (due.Count == 0) return 0;
        var synced = 0;

        var deviceKinds = due.Where(e => e.Kind != SecurityEventKinds.Audit).ToList();
        foreach (var batch in EventIngestReconciler.Batches(deviceKinds, BatchSize))
        {
            var request = new DeviceEventsRequest
            {
                Connectivity = Parse<ConnectivityEventDto>(batch, SecurityEventKinds.Connectivity),
                GpsIntegrity = Parse<GpsIntegrityEventDto>(batch, SecurityEventKinds.GpsIntegrity),
                Device = Parse<DeviceSecurityEventDto>(batch, SecurityEventKinds.Device)
            };
            synced += await SendBatchAsync(conn, batch, () => _api.PostAsync<DeviceEventsRequest, EventIngestResponse>(ApiRoutes.Security.DeviceEvents, request, ct: ct));
        }

        var audit = due.Where(e => e.Kind == SecurityEventKinds.Audit).ToList();
        foreach (var batch in EventIngestReconciler.Batches(audit, BatchSize))
        {
            var request = new AuditEventsRequest { Events = Parse<AuditEventDto>(batch, SecurityEventKinds.Audit) };
            synced += await SendBatchAsync(conn, batch, () => _api.PostAsync<AuditEventsRequest, EventIngestResponse>(ApiRoutes.Security.AuditEvents, request, ct: ct));
        }
        QueueChanged?.Invoke(this, EventArgs.Empty);
        return synced;
    }

    private async Task<int> SendBatchAsync(SQLite.SQLiteAsyncConnection conn, IReadOnlyList<LocalSecurityEvent> batch, Func<Task<EventIngestResponse>> send)
    {
        foreach (var e in batch) e.Attempts++;
        EventIngestResponse? resp;
        try
        {
            resp = await send();
        }
        catch (ApiException ex) when (ex.IsTransient || ex.Kind is ApiErrorKind.NotSignedIn or ApiErrorKind.Unauthorized or ApiErrorKind.DeviceRevoked
                                          or ApiErrorKind.Certificate)
        {
            // Not the events' fault: keep pending with backoff (same EventIds on retry ⇒ idempotent).
            var next = _backoff.NextAttemptUtc(batch.Max(b => b.Attempts), DateTime.UtcNow);
            foreach (var e in batch) { e.LastError = ex.Message; e.NextAttemptUtc = next; }
            await conn.UpdateAllAsync(batch);
            if (ex.Kind is ApiErrorKind.Network or ApiErrorKind.Timeout or ApiErrorKind.DatabaseUnavailable or ApiErrorKind.NotSignedIn
                or ApiErrorKind.Unauthorized or ApiErrorKind.DeviceRevoked or ApiErrorKind.Certificate) throw;
            return 0;
        }
        catch (ApiException ex)
        {
            // The whole batch was refused (validation / permission, or 404 from a server without the endpoint): keep every
            // event, visible in Pending Uploads with the reason; "Retry now" re-sends the same EventIds.
            foreach (var e in batch)
            {
                e.Status = QueuedEventStatus.Rejected;
                e.RejectCode = ex.Code ?? ((int?)ex.StatusCode)?.ToString(System.Globalization.CultureInfo.InvariantCulture);
                e.RejectMessage = ex.Message;
                e.LastError = ex.Message;
            }
            await conn.UpdateAllAsync(batch);
            return 0;
        }

        var result = EventIngestReconciler.Reconcile(batch.Select(b => b.EventId).ToList(), resp);
        var byId = batch.ToDictionary(b => b.EventId);
        foreach (var id in result.Synced) { byId[id].Status = QueuedEventStatus.Synced; byId[id].LastError = null; }
        foreach (var r in result.Rejected)
        {
            var e = byId[r.EventId];
            e.Status = QueuedEventStatus.Rejected;
            e.RejectCode = r.Code;
            e.RejectMessage = r.Message;
            e.LastError = r.Message ?? r.Code;
        }
        var retry = _backoff.NextAttemptUtc(1, DateTime.UtcNow);
        foreach (var id in result.Unanswered) byId[id].NextAttemptUtc = retry;
        await conn.UpdateAllAsync(batch);
        return result.Synced.Count;
    }

    private static List<T> Parse<T>(IEnumerable<LocalSecurityEvent> rows, string kind) =>
        rows.Where(r => r.Kind == kind)
            .Select(r => { try { return JsonSerializer.Deserialize<T>(r.PayloadJson, ApiClient.Json); } catch (JsonException) { return default; } })
            .Where(x => x != null).Select(x => x!).ToList();

    // ------------------------------------------------------------------ queue state (Pending Uploads screen)

    public async Task<int> PendingCountAsync()
    {
        var conn = await _db.GetAsync();
        return await conn.Table<LocalSecurityEvent>().Where(e => e.Status == QueuedEventStatus.Pending).CountAsync();
    }

    public async Task<List<LocalSecurityEvent>> RejectedAsync()
    {
        var conn = await _db.GetAsync();
        return await conn.Table<LocalSecurityEvent>().Where(e => e.Status == QueuedEventStatus.Rejected)
            .OrderByDescending(e => e.CreatedUtc).Take(200).ToListAsync();
    }

    /// <summary>Manual retry of a rejected event (same EventId ⇒ idempotent on the server).</summary>
    public async Task RetryAsync(Guid eventId)
    {
        var conn = await _db.GetAsync();
        var e = await conn.FindAsync<LocalSecurityEvent>(eventId);
        if (e == null || e.Status != QueuedEventStatus.Rejected) return;
        e.Status = QueuedEventStatus.Pending;
        e.NextAttemptUtc = DateTime.UtcNow;
        await conn.UpdateAsync(e);
        QueueChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Removes only rows the server confirmed, a week after they were created.</summary>
    public async Task PruneAsync()
    {
        var conn = await _db.GetAsync();
        var cutoff = DateTime.UtcNow - SyncedRetention;
        await conn.ExecuteAsync("DELETE FROM LocalSecurityEvent WHERE Status = ? AND CreatedUtc < ?", (int)QueuedEventStatus.Synced, cutoff.Ticks);
    }
}
