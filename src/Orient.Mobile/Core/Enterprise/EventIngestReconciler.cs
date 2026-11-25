using Orient.Contracts;
using Orient.Domain;

namespace Orient.Mobile.Core.Enterprise;

/// <summary>Local state of a queued security / connectivity / GPS / audit event.</summary>
public enum QueuedEventStatus : byte
{
    Pending = 0,
    /// <summary>Server answered accepted or duplicate (idempotent replay) — may be pruned later.</summary>
    Synced = 1,
    /// <summary>Server rejected it. Kept and shown in Pending Uploads with the reason; retried only manually.</summary>
    Rejected = 2
}

public sealed record RejectedEvent(Guid EventId, string? Code, string? Message);

public sealed record IngestReconciliation(
    IReadOnlyList<Guid> Synced,
    IReadOnlyList<RejectedEvent> Rejected,
    IReadOnlyList<Guid> Unanswered);

/// <summary>
/// Applies a device-events / audit-events response to the batch that was sent. Accepted and duplicate ⇒ synced;
/// rejected ⇒ kept with reason; ids the server did not mention (or with an unknown outcome) stay pending and are
/// re-sent with the same EventId (idempotent). Nothing is ever dropped.
/// </summary>
public static class EventIngestReconciler
{
    public static IngestReconciliation Reconcile(IReadOnlyCollection<Guid> sent, EventIngestResponse? response)
    {
        var byId = new Dictionary<Guid, EventIngestItemResult>();
        foreach (var item in response?.Items ?? Array.Empty<EventIngestItemResult>())
            byId[item.EventId] = item; // last answer wins if the server repeats an id

        var synced = new List<Guid>();
        var rejected = new List<RejectedEvent>();
        var unanswered = new List<Guid>();
        foreach (var id in sent.Distinct())
        {
            if (!byId.TryGetValue(id, out var r)) { unanswered.Add(id); continue; }
            switch (r.Outcome?.Trim().ToLowerInvariant())
            {
                case IngestOutcomes.Accepted:
                case IngestOutcomes.Duplicate:
                    synced.Add(id);
                    break;
                case IngestOutcomes.Rejected:
                    rejected.Add(new RejectedEvent(id, r.Code, r.Message));
                    break;
                default:
                    unanswered.Add(id);
                    break;
            }
        }
        return new IngestReconciliation(synced, rejected, unanswered);
    }

    /// <summary>Splits a pending queue into upload batches (oldest first) of at most <paramref name="batchSize"/>.</summary>
    public static IEnumerable<IReadOnlyList<T>> Batches<T>(IEnumerable<T> items, int batchSize)
    {
        if (batchSize < 1) batchSize = 1;
        var batch = new List<T>(batchSize);
        foreach (var i in items)
        {
            batch.Add(i);
            if (batch.Count == batchSize)
            {
                yield return batch;
                batch = new List<T>(batchSize);
            }
        }
        if (batch.Count > 0) yield return batch;
    }
}
