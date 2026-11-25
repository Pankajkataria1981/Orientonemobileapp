using Orient.Domain;

namespace Orient.Mobile.Core;

/// <summary>Outcome of one upload attempt for an outbox item.</summary>
public enum UploadOutcome
{
    /// <summary>Metadata accepted and the server reports no missing evidence.</summary>
    Complete,
    /// <summary>Metadata accepted but some evidence is still missing on the server (retry evidence later).</summary>
    PartiallyAccepted,
    /// <summary>Network error, timeout, 5xx, 503 DATABASE_UNAVAILABLE, 429. Retried with backoff.</summary>
    TransientFailure,
    /// <summary>4xx validation failure. Kept with the error for user/admin; never deleted; retried only manually.</summary>
    PermanentFailure
}

/// <summary>
/// Client outbox lifecycle (ARCHITECTURE §6). Pure functions so they can be unit-tested.
/// SavedOnDevice → PendingUpload → Uploading → ReceivedByServer → UnderVerification → Verified|Flagged|Rejected.
/// UploadError is a retryable failure state. Server states are only ever set from server responses.
/// </summary>
public static class OutboxStateMachine
{
    /// <summary>States in which the sync engine should attempt an upload.</summary>
    public static bool IsUploadable(SyncStatus s) =>
        s is SyncStatus.SavedOnDevice or SyncStatus.PendingUpload or SyncStatus.UploadError;

    /// <summary>States that mean the server has the complete transaction.</summary>
    public static bool IsServerConfirmed(SyncStatus s) =>
        s is SyncStatus.ReceivedByServer or SyncStatus.UnderVerification or SyncStatus.Verified
            or SyncStatus.Flagged or SyncStatus.Rejected;

    /// <summary>States for which a periodic sync/status poll is useful (server may still change them).</summary>
    public static bool NeedsStatusPoll(SyncStatus s) =>
        s is SyncStatus.ReceivedByServer or SyncStatus.UnderVerification or SyncStatus.Flagged;

    public static bool IsFinal(SyncStatus s) => s is SyncStatus.Verified or SyncStatus.Rejected;

    /// <summary>Transition when an upload attempt begins.</summary>
    public static SyncStatus BeginUpload(SyncStatus current)
    {
        if (!IsUploadable(current))
            throw new InvalidOperationException($"Cannot start upload from {current}.");
        return SyncStatus.Uploading;
    }

    /// <summary>Transition after an upload attempt. Returns the new status.</summary>
    public static SyncStatus AfterAttempt(SyncStatus current, UploadOutcome outcome, VerificationStatus? serverStatus = null)
    {
        if (current != SyncStatus.Uploading)
            throw new InvalidOperationException($"Attempt result applied while not uploading ({current}).");
        return outcome switch
        {
            UploadOutcome.Complete => serverStatus.HasValue ? FromServer(serverStatus.Value, evidenceComplete: true) : SyncStatus.ReceivedByServer,
            UploadOutcome.PartiallyAccepted => SyncStatus.PendingUpload,
            UploadOutcome.TransientFailure => SyncStatus.UploadError,
            UploadOutcome.PermanentFailure => SyncStatus.UploadError,
            _ => SyncStatus.UploadError
        };
    }

    /// <summary>Recovery at app start: an item stuck in Uploading (app killed mid-upload) goes back to PendingUpload.</summary>
    public static SyncStatus RecoverAfterRestart(SyncStatus current) =>
        current == SyncStatus.Uploading ? SyncStatus.PendingUpload : current;

    /// <summary>Maps server verification status to the local status. Never reports Verified unless the server said so.</summary>
    public static SyncStatus FromServer(VerificationStatus status, bool evidenceComplete) => status switch
    {
        _ when !evidenceComplete => SyncStatus.PendingUpload,
        VerificationStatus.Received => SyncStatus.ReceivedByServer,
        VerificationStatus.UnderVerification => SyncStatus.UnderVerification,
        VerificationStatus.Verified => SyncStatus.Verified,
        VerificationStatus.Flagged => SyncStatus.Flagged,
        VerificationStatus.Rejected => SyncStatus.Rejected,
        _ => SyncStatus.ReceivedByServer
    };

    /// <summary>
    /// Applies a sync/status poll result. A server-confirmed record never goes back to an upload state
    /// unless the server explicitly reports missing evidence or that it does not exist.
    /// </summary>
    public static SyncStatus ApplyStatusPoll(SyncStatus current, bool exists, VerificationStatus status, bool hasMissingEvidence)
    {
        if (current == SyncStatus.Uploading) return current; // an upload is in flight; let it finish
        if (!exists) return IsServerConfirmed(current) ? SyncStatus.PendingUpload : current;
        if (hasMissingEvidence) return SyncStatus.PendingUpload;
        return FromServer(status, evidenceComplete: true);
    }

    /// <summary>A local row may be pruned only when the server confirmed it AND the retention window passed.</summary>
    public static bool CanPrune(SyncStatus s, DateTime createdUtc, DateTime nowUtc, int retentionDays) =>
        IsServerConfirmed(s) && retentionDays > 0 && createdUtc < nowUtc.AddDays(-retentionDays);
}
