using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Orient.Contracts;
using Orient.Domain;
using Orient.Mobile.Core;
using Orient.Mobile.Data;
using Orient.Mobile.Models.Local;
using Orient.Mobile.Services.Api;

namespace Orient.Mobile.Services;

/// <summary>
/// Downloads reference data (company branding, visit masters, assignments, vehicles) and the employee's own history
/// (attendance / visits / fuel) into the encrypted DB so every screen works offline. Each part fails independently.
/// </summary>
public sealed class DataRefreshService
{
    private readonly LocalDatabase _db;
    private readonly ApiClient _api;
    private readonly SettingsService _settings;
    private readonly ILogger<DataRefreshService> _log;

    public event EventHandler? CompanyChanged;

    public DataRefreshService(LocalDatabase db, ApiClient api, SettingsService settings, ILogger<DataRefreshService> log)
    {
        _db = db;
        _api = api;
        _settings = settings;
        _log = log;
    }

    public async Task RefreshAllAsync(CancellationToken ct)
    {
        if (Connectivity.Current.NetworkAccess != NetworkAccess.Internet) return;
        await Safe("settings", () => _settings.RefreshAsync(ct));
        await Safe("company", () => RefreshCompanyAsync(ct));
        await Safe("masters", () => RefreshVisitMastersAsync(ct));
        await Safe("assigned", () => RefreshAssignmentsAsync(ct));
        await Safe("vehicles", () => RefreshVehiclesAsync(ct));
        await Safe("fleetplates", () => RefreshVehiclePlatesAsync(ct));
        await Safe("fuelworkflow", () => RefreshFuelWorkflowAsync(ct));
        await Safe("history", () => RefreshHistoryAsync(ct));
        await Safe("notifications", () => RefreshNotificationsAsync(ct));
    }

    private async Task Safe(string name, Func<Task> action)
    {
        try { await action(); }
        catch (ApiException ex) { _log.LogInformation("Refresh {Name} skipped: {Err}", name, ex.ToString()); }
        catch (Exception ex) { _log.LogWarning(ex, "Refresh {Name} failed", name); }
    }

    // ------------------------------------------------------------------ company / branding

    public async Task<(CompanyProfileDto? Profile, string? LogoPath)> GetCompanyAsync()
    {
        var conn = await _db.GetAsync();
        var row = await conn.FindAsync<LocalCompanyProfile>(1);
        if (row == null) return (null, null);
        CompanyProfileDto? dto = null;
        try { dto = JsonSerializer.Deserialize<CompanyProfileDto>(row.Json, ApiClient.Json); } catch (JsonException) { }
        return (dto, row.LogoPath != null && File.Exists(row.LogoPath) ? row.LogoPath : null);
    }

    /// <summary>Company profile and logo are anonymous endpoints, so they work before first login too.</summary>
    public async Task RefreshCompanyAsync(CancellationToken ct)
    {
        var dto = await _api.GetAsync<CompanyProfileDto>(ApiRoutes.Settings.Company, auth: false, ct: ct);
        if (dto == null) return;
        var conn = await _db.GetAsync();
        var row = await conn.FindAsync<LocalCompanyProfile>(1) ?? new LocalCompanyProfile { Id = 1 };
        row.Json = JsonSerializer.Serialize(dto, ApiClient.Json);
        row.DownloadedUtc = DateTime.UtcNow;
        var logoChanged = !string.Equals(row.LogoSha256, dto.LogoSha256, StringComparison.OrdinalIgnoreCase) || row.LogoPath == null || !File.Exists(row.LogoPath);
        if (logoChanged && !string.IsNullOrEmpty(dto.LogoSha256))
        {
            var path = Path.Combine(FileSystem.AppDataDirectory, "company_logo.img");
            var tmp = path + ".tmp";
            await _api.DownloadToFileAsync(ApiRoutes.Settings.CompanyLogo, tmp, auth: false, progress: null, ct);
            var sha = EvidenceCrypto.Sha256Hex(await File.ReadAllBytesAsync(tmp, ct));
            if (string.Equals(sha, dto.LogoSha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Move(tmp, path, overwrite: true);
                row.LogoPath = path;
                row.LogoSha256 = dto.LogoSha256;
            }
            else
            {
                File.Delete(tmp);
                _log.LogWarning("Company logo hash mismatch; keeping previous logo");
            }
        }
        await conn.InsertOrReplaceAsync(row);
        CompanyChanged?.Invoke(this, EventArgs.Empty);
    }

    // ------------------------------------------------------------------ masters

    public async Task<VisitMastersDto> GetVisitMastersAsync()
    {
        var conn = await _db.GetAsync();
        var row = await conn.FindAsync<LocalMasters>("visit");
        if (row == null) return new VisitMastersDto();
        try { return JsonSerializer.Deserialize<VisitMastersDto>(row.Json, ApiClient.Json) ?? new VisitMastersDto(); }
        catch (JsonException) { return new VisitMastersDto(); }
    }

    public async Task RefreshVisitMastersAsync(CancellationToken ct)
    {
        var dto = await _api.GetAsync<VisitMastersDto>(ApiRoutes.Visits.Masters, ct: ct);
        if (dto == null) return;
        var conn = await _db.GetAsync();
        await conn.InsertOrReplaceAsync(new LocalMasters { Name = "visit", Json = JsonSerializer.Serialize(dto, ApiClient.Json), DownloadedUtc = DateTime.UtcNow });
    }

    public async Task<List<VisitAssignmentDto>> GetAssignmentsAsync()
    {
        var conn = await _db.GetAsync();
        var rows = await conn.Table<LocalAssignment>().OrderBy(a => a.PlannedDateLocal).ToListAsync();
        var list = new List<VisitAssignmentDto>();
        foreach (var r in rows)
        {
            try
            {
                var dto = JsonSerializer.Deserialize<VisitAssignmentDto>(r.Json, ApiClient.Json);
                if (dto != null) list.Add(dto with { Status = r.Status, VisitId = r.StartedVisitId ?? dto.VisitId });
            }
            catch (JsonException) { }
        }
        return list;
    }

    public async Task RefreshAssignmentsAsync(CancellationToken ct)
    {
        var list = await _api.GetAsync<List<VisitAssignmentDto>>(ApiRoutes.Visits.Assigned, ct: ct);
        if (list == null) return;
        var conn = await _db.GetAsync();
        var existing = (await conn.Table<LocalAssignment>().ToListAsync()).ToDictionary(a => a.AssignmentId);
        await conn.RunInTransactionAsync(tx =>
        {
            foreach (var a in list)
            {
                existing.TryGetValue(a.AssignmentId, out var old);
                tx.InsertOrReplace(new LocalAssignment
                {
                    AssignmentId = a.AssignmentId,
                    Json = JsonSerializer.Serialize(a, ApiClient.Json),
                    PlannedDateLocal = a.PlannedDateLocal,
                    // A visit started on this device but not yet synced stays InProgress locally.
                    Status = old?.StartedVisitId != null && a.Status == VisitStatus.Pending ? old.Status : a.Status,
                    StartedVisitId = old?.StartedVisitId ?? a.VisitId,
                    DownloadedUtc = DateTime.UtcNow
                });
            }
            // Assignments no longer returned by the server (cancelled/reassigned) are removed unless started here.
            foreach (var old in existing.Values.Where(o => list.All(a => a.AssignmentId != o.AssignmentId) && o.StartedVisitId == null))
                tx.Delete(old);
        });
    }

    // ------------------------------------------------------------------ vehicles

    public async Task<List<LocalVehicle>> GetVehiclesAsync()
    {
        var conn = await _db.GetAsync();
        return await conn.Table<LocalVehicle>().OrderBy(v => v.RegistrationNumber).ToListAsync();
    }

    public async Task RefreshVehiclesAsync(CancellationToken ct)
    {
        var list = await _api.GetAsync<List<VehicleDto>>(ApiRoutes.Fuel.Vehicles, ct: ct);
        if (list == null) return;
        var conn = await _db.GetAsync();
        await conn.RunInTransactionAsync(tx =>
        {
            tx.DeleteAll<LocalVehicle>();
            foreach (var v in list)
                tx.Insert(new LocalVehicle
                {
                    VehicleId = v.VehicleId, RegistrationNumber = v.RegistrationNumber, RegistrationNormalized = VehicleNumber.Normalize(v.RegistrationNumber),
                    MakeModel = v.MakeModel, FuelType = v.FuelType, AllowedFuelTypes = v.AllowedFuelTypes, TankCapacity = v.TankCapacity, LastOdometerKm = v.LastOdometerKm, DownloadedUtc = DateTime.UtcNow
                });
        });
    }

    private const string FleetPlatesKey = "fleet_plates";

    /// <summary>Caches the normalised plates of every active company vehicle (plate strings only) for OCR correction.</summary>
    public async Task RefreshVehiclePlatesAsync(CancellationToken ct)
    {
        var list = await _api.GetAsync<List<string>>(ApiRoutes.Fuel.VehiclePlates, ct: ct);
        if (list == null) return;
        Preferences.Default.Set(FleetPlatesKey, string.Join('\n', list));
    }

    /// <summary>The cached company fleet plates used to correct an OCR read toward a real plate.</summary>
    public IReadOnlySet<string> GetFleetPlates()
    {
        var raw = Preferences.Default.Get(FleetPlatesKey, "");
        return raw.Length == 0 ? new HashSet<string>() : raw.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
    }

    // ------------------------------------------------------------------ fuel capture workflow

    /// <summary>The effective fuel-capture workflow last pulled for this user (empty when never synced → caller uses defaults).</summary>
    public async Task<FuelCaptureWorkflowDto> GetFuelWorkflowAsync()
    {
        var conn = await _db.GetAsync();
        var row = await conn.FindAsync<LocalMasters>("fuelworkflow");
        if (row == null) return new FuelCaptureWorkflowDto();
        try { return JsonSerializer.Deserialize<FuelCaptureWorkflowDto>(row.Json, ApiClient.Json) ?? new FuelCaptureWorkflowDto(); }
        catch (JsonException) { return new FuelCaptureWorkflowDto(); }
    }

    public async Task RefreshFuelWorkflowAsync(CancellationToken ct)
    {
        var known = (await GetFuelWorkflowAsync()).Version;
        var route = ApiRoutes.Fuel.CaptureWorkflow + (known > 0 ? "?knownVersion=" + known.ToString(CultureInfo.InvariantCulture) : "");
        var dto = await _api.GetAsync<FuelCaptureWorkflowDto>(route, ct: ct);
        if (dto == null || dto.NotModified) return;
        var conn = await _db.GetAsync();
        await conn.InsertOrReplaceAsync(new LocalMasters { Name = "fuelworkflow", Json = JsonSerializer.Serialize(dto, ApiClient.Json), DownloadedUtc = DateTime.UtcNow });
    }

    /// <summary>Last accepted odometer: online from the API when possible, otherwise the cached value.</summary>
    public async Task<long?> GetLastOdometerAsync(int vehicleId, CancellationToken ct)
    {
        var conn = await _db.GetAsync();
        var cached = await conn.FindAsync<LocalVehicle>(vehicleId);
        if (Connectivity.Current.NetworkAccess == NetworkAccess.Internet)
        {
            try
            {
                var route = ApiRoutes.Fuel.LastOdometer.Replace("{vehicleId}", vehicleId.ToString(CultureInfo.InvariantCulture));
                var value = await _api.GetAsync<long?>(route, timeout: TimeSpan.FromSeconds(10), ct: ct);
                if (value.HasValue && cached != null && value > (cached.LastOdometerKm ?? 0))
                {
                    cached.LastOdometerKm = value;
                    await conn.UpdateAsync(cached);
                }
                return value ?? cached?.LastOdometerKm;
            }
            catch (ApiException) { }
        }
        return cached?.LastOdometerKm;
    }

    // ------------------------------------------------------------------ history

    public async Task RefreshHistoryAsync(CancellationToken ct)
    {
        var to = DateTime.UtcNow;
        var from = to.AddDays(-SyncConstants.HistoryDays);
        var q = $"?fromUtc={Uri.EscapeDataString(from.ToString("O", CultureInfo.InvariantCulture))}&toUtc={Uri.EscapeDataString(to.ToString("O", CultureInfo.InvariantCulture))}";
        var conn = await _db.GetAsync();
        var unconfirmedOwners = (await conn.Table<OutboxItem>().ToListAsync())
            .Where(o => !OutboxStateMachine.IsServerConfirmed(o.Status)).Select(o => o.OwnerId).ToHashSet();

        var att = await _api.GetAsync<List<AttendanceDto>>(ApiRoutes.Attendance.Mine + q, ct: ct) ?? new();
        var visits = await _api.GetAsync<List<VisitDto>>(ApiRoutes.Visits.Mine + q, ct: ct) ?? new();
        var fuel = await _api.GetAsync<List<FuelTransactionDto>>(ApiRoutes.Fuel.Mine, ct: ct) ?? new();

        await conn.RunInTransactionAsync(tx =>
        {
            foreach (var a in att.Where(a => !unconfirmedOwners.Contains(a.AttendanceId)))
                tx.InsertOrReplace(new LocalAttendance
                {
                    AttendanceId = a.AttendanceId, AttendanceType = a.AttendanceType, Category = a.Category, ReportingLocationName = a.ReportingLocationName,
                    DeviceCaptureTimeUtc = a.DeviceCaptureTimeUtc, Latitude = a.Latitude, Longitude = a.Longitude, AccuracyMeters = a.AccuracyMeters,
                    DistanceFromLocationMeters = a.DistanceFromLocationMeters, SyncStatus = OutboxStateMachine.FromServer(a.Status, true),
                    Risk = a.Risk, FlagsText = string.Join(", ", a.Flags), FromServer = true
                });
            foreach (var v in visits.Where(v => !unconfirmedOwners.Contains(v.VisitId)))
            {
                var existing = tx.Find<LocalVisit>(v.VisitId);
                tx.InsertOrReplace(new LocalVisit
                {
                    VisitId = v.VisitId, AssignmentId = v.AssignmentId, VisitTypeName = v.VisitType, PartyName = v.PartyName, ContactPerson = v.ContactPerson,
                    Purpose = v.Purpose, Status = v.Status, CheckInUtc = v.CheckInUtc, CheckOutUtc = v.CheckOutUtc, Outcome = v.Outcome,
                    CreatedUtc = existing?.CreatedUtc ?? v.CheckInUtc ?? DateTime.UtcNow, ActivityCount = existing?.ActivityCount ?? 0,
                    VisitTypeId = existing?.VisitTypeId ?? 0, ContactPhone = existing?.ContactPhone, PlannedLocationText = existing?.PlannedLocationText,
                    SyncStatus = OutboxStateMachine.FromServer(v.Verification, true), Risk = v.Risk, FromServer = existing == null
                });
            }
            foreach (var f in fuel.Where(f => !unconfirmedOwners.Contains(f.FuelTransactionId)))
            {
                // Rows with unsynced local operations (e.g. a queued FuelAttachReceipt) were skipped above, so here the
                // server's receipt state wins: it also covers entries made on another phone or before a reinstall.
                var existingFuel = tx.Find<LocalFuel>(f.FuelTransactionId);
                tx.InsertOrReplace(new LocalFuel
                {
                    ReceiptDeferred = f.ReceiptPending,
                    ReceiptDueUtc = f.ReceiptPending ? f.ReceiptDueUtc : null,
                    ReceiptAttachedUtc = f.ReceiptPending ? null : existingFuel?.ReceiptAttachedUtc,
                    VehicleId = existingFuel?.VehicleId,
                    FuelTransactionId = f.FuelTransactionId, VehicleNumber = f.VehicleNumber, FuelType = f.FuelType, Rate = f.Rate, Quantity = f.Quantity,
                    Amount = f.Amount, OdometerKm = f.OdometerKm, FuelStationName = f.FuelStationName, DeviceCaptureTimeUtc = f.DeviceCaptureTimeUtc,
                    SyncStatus = OutboxStateMachine.FromServer(f.Status, true), Risk = f.Risk, FlagsText = string.Join(", ", f.Flags), FromServer = existingFuel == null
                });
            }
        });
    }

    public async Task RefreshNotificationsAsync(CancellationToken ct)
    {
        var list = await _api.GetAsync<List<NotificationDto>>(ApiRoutes.Common.Notifications, ct: ct);
        if (list == null) return;
        var conn = await _db.GetAsync();
        await conn.RunInTransactionAsync(tx =>
        {
            foreach (var n in list)
                tx.InsertOrReplace(new LocalNotification { NotificationId = n.NotificationId, Title = n.Title, Body = n.Body, CreatedUtc = n.CreatedUtc, IsRead = n.IsRead, Category = n.Category });
        });
    }

    public async Task MarkNotificationReadAsync(long id, CancellationToken ct)
    {
        var conn = await _db.GetAsync();
        var n = await conn.FindAsync<LocalNotification>(id);
        if (n == null || n.IsRead) return;
        try
        {
            await _api.PostAsync<object>(ApiRoutes.Common.NotificationRead.Replace("{id}", id.ToString(CultureInfo.InvariantCulture)), new { }, ct: ct);
            n.IsRead = true;
            await conn.UpdateAsync(n);
        }
        catch (ApiException) { /* stays unread; retried next time */ }
    }
}

public static class SyncConstants
{
    public const int HistoryDays = 30;
}
