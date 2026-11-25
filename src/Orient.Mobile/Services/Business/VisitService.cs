using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Data;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services.Sync;

namespace Orient.Mobile.Services.Business;

public sealed record VisitDraft(
    Guid? AssignmentId, int VisitTypeId, string VisitTypeName, int? VisitPurposeId, string PartyName, string? ContactPerson,
    string? ContactPhone, string? Purpose, string? PlannedLocationText, double? PlannedLatitude, double? PlannedLongitude, string? Remarks);

/// <summary>Visit lifecycle, each step its own idempotent outbox operation (same owner id keeps them ordered).</summary>
public sealed class VisitService
{
    private readonly LocalDatabase _db;
    private readonly OutboxWriter _outbox;
    private readonly EvidenceStore _evidence;
    private readonly SyncEngine _sync;

    public VisitService(LocalDatabase db, OutboxWriter outbox, EvidenceStore evidence, SyncEngine sync)
    {
        _db = db;
        _outbox = outbox;
        _evidence = evidence;
        _sync = sync;
    }

    public async Task<LocalVisit?> GetAsync(Guid visitId) => await (await _db.GetAsync()).FindAsync<LocalVisit>(visitId);

    public async Task<Guid> CreateAsync(VisitDraft d)
    {
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var req = new VisitCreateRequest
        {
            VisitId = id, AssignmentId = d.AssignmentId, VisitTypeId = d.VisitTypeId, VisitPurposeId = d.VisitPurposeId,
            PartyName = d.PartyName.Trim(), ContactPerson = Clean(d.ContactPerson), ContactPhone = Clean(d.ContactPhone),
            Purpose = Clean(d.Purpose), PlannedLocationText = Clean(d.PlannedLocationText), PlannedLatitude = d.PlannedLatitude,
            PlannedLongitude = d.PlannedLongitude, Remarks = Clean(d.Remarks), DeviceCreatedUtc = now
        };
        var row = new LocalVisit
        {
            VisitId = id, AssignmentId = d.AssignmentId, VisitTypeId = d.VisitTypeId, VisitTypeName = d.VisitTypeName,
            VisitPurposeId = d.VisitPurposeId, PartyName = req.PartyName, ContactPerson = req.ContactPerson, ContactPhone = req.ContactPhone,
            Purpose = req.Purpose, PlannedLocationText = req.PlannedLocationText, PlannedLatitude = d.PlannedLatitude,
            PlannedLongitude = d.PlannedLongitude, Status = VisitStatus.Pending, CreatedUtc = now, SyncStatus = SyncStatus.PendingUpload
        };
        var conn = await _db.GetAsync();
        LocalAssignment? assignment = d.AssignmentId.HasValue ? await conn.FindAsync<LocalAssignment>(d.AssignmentId.Value) : null;
        await _outbox.EnqueueAsync(OutboxOperations.VisitCreate, OwnerType.Visit, id, req, $"{LocalizationManager.T("Visit_New")} • {row.PartyName}",
            alsoInTransaction: tx =>
            {
                tx.Insert(row);
                if (assignment != null)
                {
                    assignment.StartedVisitId = id;
                    assignment.Status = VisitStatus.InProgress;
                    tx.Update(assignment);
                }
            });
        _sync.Trigger("visit-create");
        return id;
    }

    public async Task CheckInAsync(Guid visitId, FieldContext ctx, CaptureResult? selfie, string? address)
    {
        var visit = await GetAsync(visitId) ?? throw new InvalidOperationException("Visit not found");
        var now = DateTime.UtcNow;
        var (refs, rows) = await PrepareEvidenceAsync(visitId, selfie == null ? Array.Empty<CaptureResult>() : new[] { selfie }, EvidenceKind.VisitCheckInSelfie);
        var req = new VisitCheckInRequest
        {
            VisitId = visitId, DeviceCheckInUtc = now, Location = ctx.Fix, ResolvedAddress = Clean(address), Signals = ctx.Signals,
            CapturedOffline = Connectivity.Current.NetworkAccess != NetworkAccess.Internet, Evidence = refs
        };
        visit.Status = VisitStatus.InProgress;
        visit.CheckInUtc = now;
        visit.SyncStatus = SyncStatus.PendingUpload;
        await _outbox.EnqueueAsync(OutboxOperations.VisitCheckIn, OwnerType.Visit, visitId, req,
            $"{LocalizationManager.T("Visit_CheckIn")} • {visit.PartyName}", rows, tx => tx.Update(visit));
        _sync.Trigger("visit-checkin");
    }

    public async Task AddActivityAsync(Guid visitId, string? notes, string? workDetails, string? contactDetails,
        IReadOnlyList<ChecklistItemDto> checklist, IReadOnlyList<CaptureResult> photos)
    {
        var visit = await GetAsync(visitId) ?? throw new InvalidOperationException("Visit not found");
        var (refs, rows) = await PrepareEvidenceAsync(visitId, photos, EvidenceKind.VisitSupportingPhoto);
        var req = new VisitActivityRequest
        {
            ActivityId = Guid.NewGuid(), VisitId = visitId, DeviceCapturedUtc = DateTime.UtcNow, Notes = Clean(notes),
            WorkDetails = Clean(workDetails), ContactDetails = Clean(contactDetails), Checklist = checklist, Evidence = refs
        };
        visit.ActivityCount++;
        visit.SyncStatus = SyncStatus.PendingUpload;
        await _outbox.EnqueueAsync(OutboxOperations.VisitActivity, OwnerType.Visit, visitId, req,
            $"{LocalizationManager.T("Visit_Activity")} • {visit.PartyName}", rows, tx => tx.Update(visit));
        _sync.Trigger("visit-activity");
    }

    public async Task CheckOutAsync(Guid visitId, FieldContext ctx, VisitOutcome outcome, string? workCompleted, bool followUp,
        DateTime? followUpDateUtc, string? nextAction, string? remarks, CaptureResult? photo)
    {
        var visit = await GetAsync(visitId) ?? throw new InvalidOperationException("Visit not found");
        var now = DateTime.UtcNow;
        var (refs, rows) = await PrepareEvidenceAsync(visitId, photo == null ? Array.Empty<CaptureResult>() : new[] { photo }, EvidenceKind.VisitCheckOutPhoto);
        var req = new VisitCheckOutRequest
        {
            VisitId = visitId, DeviceCheckOutUtc = now, Location = ctx.Fix, Outcome = outcome, WorkCompleted = Clean(workCompleted),
            FollowUpRequired = followUp, FollowUpDateUtc = followUp ? followUpDateUtc : null, NextAction = Clean(nextAction),
            Remarks = Clean(remarks), CapturedOffline = Connectivity.Current.NetworkAccess != NetworkAccess.Internet, Evidence = refs
        };
        visit.Status = VisitStatus.Completed;
        visit.CheckOutUtc = now;
        visit.Outcome = outcome;
        visit.SyncStatus = SyncStatus.PendingUpload;
        await _outbox.EnqueueAsync(OutboxOperations.VisitCheckOut, OwnerType.Visit, visitId, req,
            $"{LocalizationManager.T("Visit_CheckOut")} • {visit.PartyName}", rows, tx => tx.Update(visit));
        _sync.Trigger("visit-checkout");
    }

    private async Task<(List<EvidenceRef> Refs, List<LocalEvidence> Rows)> PrepareEvidenceAsync(Guid visitId, IEnumerable<CaptureResult> captures, EvidenceKind defaultKind)
    {
        var refs = new List<EvidenceRef>();
        var rows = new List<LocalEvidence>();
        foreach (var c in captures)
        {
            var kind = c.Kind == 0 ? defaultKind : c.Kind;
            var (r, row) = await _evidence.PrepareAsync(c.Jpeg, OwnerType.Visit, visitId, kind, "image/jpeg", c.CapturedUtc, c.Quality, c.FacesDetected, c.LivenessPassed);
            refs.Add(r);
            rows.Add(row);
        }
        return (refs, rows);
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
