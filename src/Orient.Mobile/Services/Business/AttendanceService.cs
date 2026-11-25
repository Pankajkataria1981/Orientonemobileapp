using Orient.Contracts;
using Orient.Contracts.Auth;
using Orient.Domain;
using Orient.Mobile.Core;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services.Sync;

namespace Orient.Mobile.Services.Business;

public sealed class AttendanceService
{
    private readonly OutboxWriter _outbox;
    private readonly EvidenceStore _evidence;
    private readonly SettingsService _settings;
    private readonly SyncEngine _sync;

    public AttendanceService(OutboxWriter outbox, EvidenceStore evidence, SettingsService settings, SyncEngine sync)
    {
        _outbox = outbox;
        _evidence = evidence;
        _settings = settings;
        _sync = sync;
    }

    public async Task<Guid> SubmitAsync(AttendanceType type, AttendanceCategory category, ReportingLocationDto? location,
        FieldContext ctx, CaptureResult? selfie, string? remarks)
    {
        var settings = await _settings.GetAsync();
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var evidenceRows = new List<LocalEvidence>();
        var refs = new List<EvidenceRef>();
        if (selfie != null)
        {
            var (r, row) = await _evidence.PrepareAsync(selfie.Jpeg, OwnerType.Attendance, id, EvidenceKind.AttendanceSelfie, "image/jpeg",
                selfie.CapturedUtc, selfie.Quality, selfie.FacesDetected, selfie.LivenessPassed);
            refs.Add(r);
            evidenceRows.Add(row);
        }
        var request = new AttendanceSubmitRequest
        {
            AttendanceId = id,
            AttendanceType = type,
            Category = category,
            ReportingLocationId = location?.LocationId,
            DeviceCaptureTimeUtc = now,
            Location = ctx.Fix,
            Signals = ctx.Signals,
            Remarks = string.IsNullOrWhiteSpace(remarks) ? null : remarks.Trim(),
            CapturedOffline = Connectivity.Current.NetworkAccess != NetworkAccess.Internet,
            SettingsVersion = settings.Version,
            Evidence = refs
        };
        double? distance = ctx.Fix != null && location != null
            ? GeoMath.DistanceMeters(ctx.Fix.Latitude, ctx.Fix.Longitude, location.Latitude, location.Longitude) : null;
        var display = new LocalAttendance
        {
            AttendanceId = id,
            AttendanceType = type,
            Category = category,
            ReportingLocationName = location?.Name,
            DeviceCaptureTimeUtc = now,
            Latitude = ctx.Fix?.Latitude,
            Longitude = ctx.Fix?.Longitude,
            AccuracyMeters = ctx.Fix?.AccuracyMeters,
            DistanceFromLocationMeters = distance,
            SyncStatus = SyncStatus.PendingUpload
        };
        await _outbox.EnqueueAsync(OutboxOperations.AttendanceSubmit, OwnerType.Attendance, id, request,
            $"{LocalizationManager.T("Home_MarkAttendance")} • {LocalizationManager.T("AttCat_" + category)}",
            evidenceRows, tx => tx.Insert(display));
        _sync.Trigger("attendance");
        return id;
    }
}
