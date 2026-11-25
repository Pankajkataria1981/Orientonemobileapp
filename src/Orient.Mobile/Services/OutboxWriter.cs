using System.Text.Json;
using Orient.Domain;
using Orient.Mobile.Data;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services.Api;
using SQLite;

namespace Orient.Mobile.Services;

/// <summary>
/// Writes a business action atomically: outbox row + evidence rows + local display row in ONE SQLite transaction
/// (ARCHITECTURE §6.1 — saved on device first, then synchronised).
/// </summary>
public sealed class OutboxWriter
{
    private readonly LocalDatabase _db;
    private readonly Enterprise.SecurityEventService _audit;
    private static long _sequenceSeed = DateTime.UtcNow.Ticks;

    public OutboxWriter(LocalDatabase db, Enterprise.SecurityEventService audit)
    {
        _db = db;
        _audit = audit;
    }

    public event EventHandler? ItemQueued;

    public async Task<OutboxItem> EnqueueAsync<TPayload>(string operation, OwnerType ownerType, Guid ownerId, TPayload payload,
        string displayTitle, IEnumerable<LocalEvidence>? evidence = null, Action<SQLiteConnection>? alsoInTransaction = null)
    {
        var now = DateTime.UtcNow;
        var item = new OutboxItem
        {
            Id = Guid.NewGuid(),
            OwnerId = ownerId,
            OwnerType = ownerType,
            Operation = operation,
            PayloadJson = JsonSerializer.Serialize(payload, ApiClient.Json),
            Status = SyncStatus.PendingUpload,
            NextAttemptUtc = now,
            CreatedUtc = now,
            Sequence = Interlocked.Increment(ref _sequenceSeed),
            DisplayTitle = displayTitle
        };
        var conn = await _db.GetAsync();
        await conn.RunInTransactionAsync(tx =>
        {
            tx.Insert(item);
            if (evidence != null)
                foreach (var e in evidence) tx.Insert(e);
            alsoInTransaction?.Invoke(tx);
        });
        ItemQueued?.Invoke(this, EventArgs.Empty);
        // Device-side audit "saved locally" (operation + owner id only; the payload is never copied into the audit).
        await _audit.AuditAsync("Device", "SavedLocally", ownerType.ToString(), ownerId.ToString(),
            metadata: new Dictionary<string, string?> { ["operation"] = operation, ["evidence"] = (evidence?.Count() ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture) });
        return item;
    }
}
