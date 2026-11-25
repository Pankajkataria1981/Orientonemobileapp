using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Core.Enterprise;
using Orient.Mobile.Data;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services.Api;

namespace Orient.Mobile.Services.Enterprise;

/// <summary>
/// Broadcast inbox (design §6): pulled on sync / heartbeat / WorkManager (no push in this build), cached in the encrypted
/// DB, local notification per new message on its priority channel. Read receipts and acknowledgements are queued in the
/// outbox (AckId ⇒ idempotent) so they also work offline. Sender functions: meta, create (idempotent BroadcastId),
/// sent list and per-broadcast report.
/// </summary>
public sealed class BroadcastService
{
    private const int MaxNotificationsPerPoll = 10;

    private readonly LocalDatabase _db;
    private readonly ApiClient _api;
    private readonly OutboxWriter _outbox;
    private readonly SettingsService _settings;
    private readonly ILocalNotificationService _notifications;
    private readonly IFileService _files;
    private readonly SecurityEventService _audit;
    private readonly ILogger<BroadcastService> _log;
    private readonly SemaphoreSlim _pollLock = new(1, 1);

    public event EventHandler? InboxChanged;

    public BroadcastService(LocalDatabase db, ApiClient api, OutboxWriter outbox, SettingsService settings, ILocalNotificationService notifications,
        IFileService files, SecurityEventService audit, ILogger<BroadcastService> log)
    {
        _db = db;
        _api = api;
        _outbox = outbox;
        _settings = settings;
        _notifications = notifications;
        _files = files;
        _audit = audit;
        _log = log;
    }

    public bool Enabled => _settings.Current.GetBool(SettingKeys.BroadcastEnabled);

    // ------------------------------------------------------------------ inbox

    public async Task<List<LocalBroadcast>> GetInboxAsync()
    {
        var conn = await _db.GetAsync();
        return await conn.Table<LocalBroadcast>().OrderByDescending(b => b.SentUtc).Take(500).ToListAsync();
    }

    public async Task<LocalBroadcast?> FindAsync(Guid id) => await (await _db.GetAsync()).FindAsync<LocalBroadcast>(id);

    public static InboxMessage ToMessage(LocalBroadcast b) => new(b.BroadcastId, b.Title, b.Body, b.SenderName, b.CategoryCode, b.Priority,
        b.RequireAck, DateTime.SpecifyKind(b.SentUtc, DateTimeKind.Utc), b.ExpiresUtc, b.ReadUtc != null, b.AckUtc != null);

    public async Task<int> UnreadCountAsync()
    {
        var conn = await _db.GetAsync();
        return await conn.Table<LocalBroadcast>().Where(b => b.ReadUtc == null).CountAsync();
    }

    /// <summary>The newest emergency that still needs reading / acknowledging (prominent banner), or null.</summary>
    public async Task<LocalBroadcast?> AttentionNeededAsync()
    {
        var list = await GetInboxAsync();
        return list.FirstOrDefault(b => InboxFilter.NeedsAttention(ToMessage(b)));
    }

    /// <summary>GET broadcasts/inbox?since= — stores new/changed messages and notifies the new unread ones.</summary>
    public async Task<int> PollInboxAsync(CancellationToken ct)
    {
        if (!Enabled) return 0;
        if (!await _pollLock.WaitAsync(0, ct)) return 0;
        try
        {
            var since = await _db.GetStateTimeAsync(StateKeys.InboxSinceUtc);
            var route = since is DateTime s
                ? $"{ApiRoutes.Broadcasts.Inbox}?since={Uri.EscapeDataString(s.ToString("O", CultureInfo.InvariantCulture))}"
                : ApiRoutes.Broadcasts.Inbox;
            BroadcastInboxResponse? resp;
            try { resp = await _api.GetAsync<BroadcastInboxResponse>(route, ct: ct); }
            catch (ApiException ex) when (ex.Kind is ApiErrorKind.NotFound or ApiErrorKind.Forbidden)
            {
                _log.LogInformation("Inbox not available: {Err}", ex.Message);
                return 0;
            }
            if (resp == null) return 0;

            var conn = await _db.GetAsync();
            var fresh = new List<LocalBroadcast>();
            await conn.RunInTransactionAsync(tx =>
            {
                foreach (var i in resp.Items)
                {
                    var row = tx.Find<LocalBroadcast>(i.BroadcastId);
                    var isNew = row == null;
                    row ??= new LocalBroadcast { BroadcastId = i.BroadcastId, ReceivedUtc = DateTime.UtcNow };
                    row.Title = i.Title;
                    row.Body = i.Body;
                    row.CategoryCode = i.CategoryCode;
                    row.CategoryName = i.CategoryName;
                    row.CategoryNameHi = i.CategoryNameHi;
                    row.Priority = i.Priority;
                    row.RequireAck = i.RequireAck;
                    row.SenderName = i.SenderName;
                    row.SentUtc = i.SentUtc;
                    row.ExpiresUtc = i.ExpiresUtc;
                    row.HasAttachment = i.HasAttachment;
                    row.AttachmentContentType = i.AttachmentContentType;
                    // A local read/ack (possibly still queued) is never undone by an older server state.
                    row.ReadUtc ??= i.ReadUtc;
                    row.AckUtc ??= i.AcknowledgedUtc;
                    tx.InsertOrReplace(row);
                    if (isNew && row.ReadUtc == null && !row.Notified) fresh.Add(row);
                }
            });
            if (resp.ServerTimeUtc > DateTime.MinValue) await _db.SetStateTimeAsync(StateKeys.InboxSinceUtc, DateTime.SpecifyKind(resp.ServerTimeUtc, DateTimeKind.Utc));

            foreach (var b in fresh.OrderByDescending(b => b.Priority).ThenByDescending(b => b.SentUtc).Take(MaxNotificationsPerPoll))
            {
                Notify(b);
                b.Notified = true;
                await conn.UpdateAsync(b);
            }
            if (resp.Items.Count > 0) InboxChanged?.Invoke(this, EventArgs.Empty);
            return fresh.Count;
        }
        finally { _pollLock.Release(); }
    }

    private void Notify(LocalBroadcast b)
    {
        try
        {
            var prefix = b.Priority == BroadcastPriority.Emergency ? LocalizationManager.T("Inbox_EmergencyPrefix") + " " : "";
            _notifications.Show(NotificationIdFor(b.BroadcastId), NotificationChannels.For(b.Priority), prefix + b.Title,
                b.Body.Length > 200 ? b.Body[..200] + "…" : b.Body);
        }
        catch (Exception ex) { _log.LogWarning(ex, "Broadcast notification failed"); }
    }

    /// <summary>Stable positive notification id per message (away from the tracking/location ids 4101/4201).</summary>
    public static int NotificationIdFor(Guid id) => 10_000 + (int)(BitConverter.ToUInt32(id.ToByteArray(), 0) % 1_000_000);

    /// <summary>Opening a message marks it read locally at once and queues the read receipt.</summary>
    public async Task MarkReadAsync(Guid id)
    {
        var conn = await _db.GetAsync();
        var b = await conn.FindAsync<LocalBroadcast>(id);
        if (b == null || b.ReadUtc != null) return;
        var now = DateTime.UtcNow;
        b.ReadUtc = now;
        await _outbox.EnqueueAsync(EnterpriseOperations.BroadcastRead, EnterpriseOperations.BroadcastOwner, id, new BroadcastReadRequest { ReadUtc = now },
            LocalizationManager.F("Inbox_OutboxRead", Short(b.Title)), alsoInTransaction: tx => tx.Update(b));
        InboxChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Acknowledgement for RequireAck messages (AckId ⇒ idempotent; queued when offline).</summary>
    public async Task AcknowledgeAsync(Guid id)
    {
        var conn = await _db.GetAsync();
        var b = await conn.FindAsync<LocalBroadcast>(id);
        if (b == null || b.AckUtc != null) return;
        var now = DateTime.UtcNow;
        b.AckUtc = now;
        b.ReadUtc ??= now;
        await _outbox.EnqueueAsync(EnterpriseOperations.BroadcastAck, EnterpriseOperations.BroadcastOwner, id,
            new BroadcastAckRequest { AckId = Guid.NewGuid(), AckUtc = now }, LocalizationManager.F("Inbox_OutboxAck", Short(b.Title)),
            alsoInTransaction: tx => tx.Update(b));
        await _audit.AuditAsync(PermissionModules.Broadcast, "Acknowledged", "Broadcast", id.ToString());
        InboxChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Downloads the attachment (online) into the shareable cache and opens it in a viewer app.</summary>
    public async Task<bool> OpenAttachmentAsync(LocalBroadcast b, CancellationToken ct)
    {
        var bytes = await _api.DownloadBytesAsync(ApiRoutes.Broadcasts.Attachment.Replace("{id}", b.BroadcastId.ToString()), null, 25 * 1024 * 1024, ct);
        var type = string.IsNullOrWhiteSpace(b.AttachmentContentType) ? "application/octet-stream" : b.AttachmentContentType!;
        var ext = type switch { "application/pdf" => ".pdf", "image/jpeg" => ".jpg", "image/png" => ".png", _ => ".bin" };
        var dir = Path.Combine(_files.ShareableCacheFolder, "attachments");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "message_" + b.BroadcastId.ToString("N")[..8] + ext);
        await File.WriteAllBytesAsync(path, bytes, ct);
        return _files.OpenWithViewer(path, type);
    }

    private static string Short(string s) => s.Length <= 40 ? s : s[..40] + "…";

    // ------------------------------------------------------------------ sender functions (online)

    public Task<BroadcastMetaResponse> GetMetaAsync(CancellationToken ct) => _api.GetAsync<BroadcastMetaResponse>(ApiRoutes.Broadcasts.Meta, ct: ct);

    /// <summary>
    /// Sends now when online; on a transport failure the same request (same BroadcastId) is queued in the outbox.
    /// Returns the server result, or null when it was queued.
    /// </summary>
    public async Task<BroadcastCreateResult?> CreateAsync(BroadcastCreateRequest request, CancellationToken ct)
    {
        await _audit.AuditAsync(PermissionModules.Broadcast, "CreateRequested", "Broadcast", request.BroadcastId.ToString(),
            metadata: new Dictionary<string, string?> { ["priority"] = request.Priority.ToString(), ["targets"] = request.Targets.Count.ToString(CultureInfo.InvariantCulture) });
        if (Connectivity.Current.NetworkAccess == NetworkAccess.Internet)
        {
            try { return await _api.PostAsync<BroadcastCreateRequest, BroadcastCreateResult>(ApiRoutes.Broadcasts.Create, request, ct: ct); }
            catch (ApiException ex) when (ex.IsTransient) { _log.LogInformation("Broadcast create deferred: {Err}", ex.Message); }
        }
        await _outbox.EnqueueAsync(EnterpriseOperations.BroadcastCreate, EnterpriseOperations.BroadcastOwner, request.BroadcastId, request,
            LocalizationManager.F("Broadcast_OutboxCreate", Short(request.Title)));
        return null;
    }

    /// <summary>Contract assumption: GET broadcasts/sent returns a JSON array of BroadcastSentItemDto.</summary>
    public Task<List<BroadcastSentItemDto>> GetSentAsync(CancellationToken ct) => _api.GetAsync<List<BroadcastSentItemDto>>(ApiRoutes.Broadcasts.Sent, ct: ct);

    public Task<BroadcastReportResponse> GetReportAsync(Guid id, CancellationToken ct) =>
        _api.GetAsync<BroadcastReportResponse>(ApiRoutes.Broadcasts.Report.Replace("{id}", id.ToString()), ct: ct);

    // ------------------------------------------------------------------ outbox upload (called by the sync engine)

    public async Task<string?> SendAsync(OutboxItem item, CancellationToken ct)
    {
        var id = item.OwnerId.ToString();
        switch (item.Operation)
        {
            case EnterpriseOperations.BroadcastRead:
                await _api.PostJsonAsync<JsonElement>(ApiRoutes.Broadcasts.Read.Replace("{id}", id), item.PayloadJson, ct);
                return null;
            case EnterpriseOperations.BroadcastAck:
                await _api.PostJsonAsync<JsonElement>(ApiRoutes.Broadcasts.Ack.Replace("{id}", id), item.PayloadJson, ct);
                return null;
            case EnterpriseOperations.BroadcastCreate:
                var r = await _api.PostJsonAsync<BroadcastCreateResult>(ApiRoutes.Broadcasts.Create, item.PayloadJson, ct);
                return r == null ? null : LocalizationManager.F("Broadcast_Recipients", r.ResolvedRecipientCount);
            default:
                throw new ApiException(ApiErrorKind.Validation, $"Unknown operation {item.Operation}");
        }
    }
}
