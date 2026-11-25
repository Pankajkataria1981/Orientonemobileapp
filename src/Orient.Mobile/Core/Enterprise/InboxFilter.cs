using Orient.Domain;

namespace Orient.Mobile.Core.Enterprise;

/// <summary>The fields of a cached inbox message the filter needs.</summary>
public sealed record InboxMessage(
    Guid BroadcastId,
    string Title,
    string Body,
    string? SenderName,
    string CategoryCode,
    BroadcastPriority Priority,
    bool RequireAck,
    DateTime SentUtc,
    DateTime? ExpiresUtc,
    bool IsRead,
    bool IsAcknowledged);

public sealed record InboxQuery(string? Search = null, BroadcastPriority? Priority = null, string? CategoryCode = null, bool UnreadOnly = false,
    bool IncludeExpired = true);

/// <summary>Search + filter + order for the inbox (pure, offline). Unacknowledged emergencies first, then newest.</summary>
public static class InboxFilter
{
    public static IReadOnlyList<InboxMessage> Apply(IEnumerable<InboxMessage> messages, InboxQuery q, DateTime utcNow)
    {
        var s = q.Search?.Trim();
        return messages
            .Where(m => q.Priority == null || m.Priority == q.Priority)
            .Where(m => string.IsNullOrEmpty(q.CategoryCode) || string.Equals(m.CategoryCode, q.CategoryCode, StringComparison.OrdinalIgnoreCase))
            .Where(m => !q.UnreadOnly || !m.IsRead)
            .Where(m => q.IncludeExpired || m.ExpiresUtc == null || m.ExpiresUtc > utcNow)
            .Where(m => string.IsNullOrEmpty(s)
                        || m.Title.Contains(s, StringComparison.CurrentCultureIgnoreCase)
                        || m.Body.Contains(s, StringComparison.CurrentCultureIgnoreCase)
                        || (m.SenderName ?? "").Contains(s, StringComparison.CurrentCultureIgnoreCase))
            .OrderByDescending(m => NeedsAttention(m))
            .ThenByDescending(m => m.SentUtc)
            .ToList();
    }

    /// <summary>An emergency that still needs the employee's acknowledgement (prominent banner).</summary>
    public static bool NeedsAttention(InboxMessage m) =>
        m.Priority == BroadcastPriority.Emergency && (m.RequireAck ? !m.IsAcknowledged : !m.IsRead);

    public static int UnreadCount(IEnumerable<InboxMessage> messages) => messages.Count(m => !m.IsRead);
}
