using Orient.Domain;

namespace Orient.Mobile.Core.Enterprise;

/// <summary>
/// Outbox operations of the enterprise modules. They use the same durable outbox (idempotent client GUIDs, permanent
/// errors kept visible) but are not part of the sync/status verification poll: their final state comes from the
/// module's own endpoint response.
/// </summary>
public static class EnterpriseOperations
{
    public const string LeaveCreate = "LeaveCreate";
    public const string LeaveAttachment = "LeaveAttachment";
    public const string LeaveWithdraw = "LeaveWithdraw";
    public const string LeaveRespond = "LeaveRespond";
    /// <summary>An approver's decision INTENT ("Pending — not final until the server confirms").</summary>
    public const string LeaveDecision = "LeaveDecision";
    public const string BroadcastCreate = "BroadcastCreate";
    public const string BroadcastRead = "BroadcastRead";
    public const string BroadcastAck = "BroadcastAck";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        LeaveCreate, LeaveAttachment, LeaveWithdraw, LeaveRespond, LeaveDecision, BroadcastCreate, BroadcastRead, BroadcastAck
    };

    public static bool Is(string? operation) => operation != null && All.Contains(operation);

    /// <summary>
    /// Local-only owner types for enterprise outbox rows (never sent to sync/status; the server's OwnerType enum has
    /// no such members). Values ≥ 100 so they can never clash with Orient.Domain.OwnerType.
    /// </summary>
    public const OwnerType LeaveOwner = (OwnerType)100;
    public const OwnerType BroadcastOwner = (OwnerType)101;
}
