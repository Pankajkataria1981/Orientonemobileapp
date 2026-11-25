using System.Globalization;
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

/// <summary>Outbox payload of a queued leave attachment upload (the encrypted file stays in LocalLeaveAttachment).</summary>
public sealed record LeaveAttachmentOutboxPayload(Guid LeaveRequestId, Guid AttachmentId);

/// <summary>A decision intent queued on this phone for a leave request (not final until the server confirms).</summary>
public sealed record LeaveDecisionIntent(Guid LeaveRequestId, Guid DecisionIntentId, LeaveDecision Decision, string Remarks,
    LocalActionState State, string? Error, DateTime CreatedUtc);

/// <summary>
/// Leave (design §4): masters / balance / own requests / approvals cached in the encrypted DB; apply, withdraw,
/// clarification reply and approver decisions are written to the durable outbox first (client GUIDs ⇒ idempotent) and
/// shown as "Saved on device" / "Pending upload" until the server accepts them.
/// </summary>
public sealed class LeaveService
{
    private const string MastersKey = "leave.masters";
    private const string BalanceKey = "leave.balance";
    private const string ApprovalsKey = "leave.approvals";

    private readonly LocalDatabase _db;
    private readonly ApiClient _api;
    private readonly OutboxWriter _outbox;
    private readonly SecureKeyStore _keys;
    private readonly SecurityEventService _audit;
    private readonly ILogger<LeaveService> _log;

    public LeaveService(LocalDatabase db, ApiClient api, OutboxWriter outbox, SecureKeyStore keys, SecurityEventService audit, ILogger<LeaveService> log)
    {
        _db = db;
        _api = api;
        _outbox = outbox;
        _keys = keys;
        _audit = audit;
        _log = log;
    }

    private static bool Online => Connectivity.Current.NetworkAccess == NetworkAccess.Internet;

    // ------------------------------------------------------------------ cached reference data

    public Task<LeaveMastersResponse?> GetMastersAsync() => GetCachedAsync<LeaveMastersResponse>(MastersKey);
    public Task<LeaveBalanceResponse?> GetBalanceAsync() => GetCachedAsync<LeaveBalanceResponse>(BalanceKey);
    public async Task<List<LeaveRequestDto>> GetApprovalsAsync() => await GetCachedAsync<List<LeaveRequestDto>>(ApprovalsKey) ?? new();

    public async Task<DateTime?> CachedAtAsync(string which)
    {
        var conn = await _db.GetAsync();
        return (await conn.FindAsync<LocalMasters>(which))?.DownloadedUtc;
    }

    public const string MastersCacheName = MastersKey;
    public const string ApprovalsCacheName = ApprovalsKey;

    public async Task RefreshMastersAsync(CancellationToken ct)
    {
        var m = await _api.GetAsync<LeaveMastersResponse>(ApiRoutes.Leave.Masters, ct: ct);
        if (m != null) await PutCachedAsync(MastersKey, m);
    }

    public async Task RefreshBalanceAsync(CancellationToken ct)
    {
        var b = await _api.GetAsync<LeaveBalanceResponse>(ApiRoutes.Leave.Balance, ct: ct);
        if (b != null) await PutCachedAsync(BalanceKey, b);
    }

    /// <summary>Contract assumption: GET leave/approvals returns a JSON array of LeaveRequestDto.</summary>
    public async Task RefreshApprovalsAsync(CancellationToken ct)
    {
        var list = await _api.GetAsync<List<LeaveRequestDto>>(ApiRoutes.Leave.Approvals, ct: ct);
        if (list != null) await PutCachedAsync(ApprovalsKey, list);
    }

    private async Task<T?> GetCachedAsync<T>(string name) where T : class
    {
        var conn = await _db.GetAsync();
        var row = await conn.FindAsync<LocalMasters>(name);
        if (row == null) return null;
        try { return JsonSerializer.Deserialize<T>(row.Json, ApiClient.Json); }
        catch (JsonException) { return null; }
    }

    private async Task PutCachedAsync<T>(string name, T value)
    {
        var conn = await _db.GetAsync();
        await conn.InsertOrReplaceAsync(new LocalMasters { Name = name, Json = JsonSerializer.Serialize(value, ApiClient.Json), DownloadedUtc = DateTime.UtcNow });
    }

    // ------------------------------------------------------------------ own requests

    public async Task<List<LocalLeave>> GetMineAsync()
    {
        var conn = await _db.GetAsync();
        return await conn.Table<LocalLeave>().OrderByDescending(l => l.FromDateLocal).Take(300).ToListAsync();
    }

    /// <summary>Contract assumption: GET leave/mine returns a JSON array of LeaveRequestDto.</summary>
    public async Task RefreshMineAsync(CancellationToken ct)
    {
        var from = DateTime.Today.AddDays(-400).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var to = DateTime.Today.AddDays(400).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var list = await _api.GetAsync<List<LeaveRequestDto>>($"{ApiRoutes.Leave.Mine}?from={from}&to={to}", ct: ct);
        if (list == null) return;
        var conn = await _db.GetAsync();
        await conn.RunInTransactionAsync(tx =>
        {
            foreach (var r in list)
            {
                var row = tx.Find<LocalLeave>(r.LeaveRequestId) ?? new LocalLeave { LeaveRequestId = r.LeaveRequestId, CreatedUtc = r.ServerReceivedUtc };
                Apply(row, r);
                tx.InsertOrReplace(row);
            }
        });
    }

    private static void Apply(LocalLeave row, LeaveRequestDto r)
    {
        row.Kind = r.LeaveKind;
        row.LeaveTypeId = r.LeaveTypeId;
        row.LeaveTypeName = r.LeaveTypeName;
        row.PurposeId = r.PurposeId;
        row.PurposeName = r.PurposeName;
        row.MarriageFor = r.MarriageFor;
        row.FromDateLocal = r.FromDateLocal;
        row.ToDateLocal = r.ToDateLocal;
        row.FromTimeLocal = r.FromTimeLocal;
        row.ToTimeLocal = r.ToTimeLocal;
        row.DurationMinutes = r.DurationMinutes;
        row.DayCount = r.WorkingDayCount ?? r.DayCount;
        row.Remarks = r.Remarks;
        row.ServerStatus = r.Status;
        row.ServerJson = JsonSerializer.Serialize(r, ApiClient.Json);
        row.ServerUpdatedUtc = DateTime.UtcNow;
    }

    public static LeaveRequestDto? ServerDto(LocalLeave l)
    {
        if (string.IsNullOrEmpty(l.ServerJson)) return null;
        try { return JsonSerializer.Deserialize<LeaveRequestDto>(l.ServerJson, ApiClient.Json); }
        catch (JsonException) { return null; }
    }

    /// <summary>Outbox rows of each leave request (to show Saved on device / Pending upload / Upload error).</summary>
    public async Task<ILookup<Guid, OutboxItem>> OutboxByLeaveAsync()
    {
        var conn = await _db.GetAsync();
        var items = await conn.Table<OutboxItem>().Where(o => o.OwnerType == EnterpriseOperations.LeaveOwner).ToListAsync();
        return items.ToLookup(i => i.OwnerId);
    }

    /// <summary>Saves the request on the phone first (outbox + display row in one transaction), then sync uploads it.</summary>
    public async Task SubmitAsync(LeaveSubmitRequest request, LocalLeave display, PickedAttachment? attachment)
    {
        display.CreatedUtc = DateTime.UtcNow;
        display.HasLocalAttachment = attachment != null;
        await _outbox.EnqueueAsync(EnterpriseOperations.LeaveCreate, EnterpriseOperations.LeaveOwner, request.LeaveRequestId, request,
            LocalizationManager.F("Leave_OutboxApply", display.FromDateLocal.ToString("dd MMM", LocalizationManager.Instance.Culture)),
            alsoInTransaction: tx => tx.InsertOrReplace(display));
        if (attachment != null) await QueueAttachmentAsync(request.LeaveRequestId, attachment);
        await _audit.AuditAsync(PermissionModules.Leave, "ApplySavedLocally", "LeaveRequest", request.LeaveRequestId.ToString(),
            metadata: new Dictionary<string, string?> { ["kind"] = request.LeaveKind.ToString(), ["hasAttachment"] = (attachment != null).ToString() });
    }

    private async Task QueueAttachmentAsync(Guid leaveId, PickedAttachment a)
    {
        var id = Guid.NewGuid();
        var key = await _keys.GetEvidenceKeyAsync();
        var sha = EvidenceCrypto.Sha256Hex(a.Content);
        var dir = Path.Combine(FileSystem.AppDataDirectory, "leave_attachments");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, id.ToString("N") + ".bin");
        // Medical documents are encrypted at rest (same AES-256-GCM envelope as evidence) and deleted after upload.
        await File.WriteAllBytesAsync(path, EvidenceCrypto.Encrypt(a.Content, key, id.ToByteArray()));
        var row = new LocalLeaveAttachment
        {
            AttachmentId = id, LeaveRequestId = leaveId, FileName = a.FileName, ContentType = a.ContentType, EncryptedPath = path,
            Sha256 = sha, SizeBytes = a.Content.LongLength, CreatedUtc = DateTime.UtcNow
        };
        await _outbox.EnqueueAsync(EnterpriseOperations.LeaveAttachment, EnterpriseOperations.LeaveOwner, leaveId,
            new LeaveAttachmentOutboxPayload(leaveId, id), LocalizationManager.T("Leave_OutboxAttachment"), alsoInTransaction: tx => tx.Insert(row));
    }

    public async Task WithdrawAsync(Guid leaveId, string? reason)
    {
        var req = new LeaveWithdrawRequest { WithdrawIntentId = Guid.NewGuid(), Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(), DeviceActionUtc = DateTime.UtcNow };
        await _outbox.EnqueueAsync(EnterpriseOperations.LeaveWithdraw, EnterpriseOperations.LeaveOwner, leaveId, req, LocalizationManager.T("Leave_OutboxWithdraw"));
        await _audit.AuditAsync(PermissionModules.Leave, "WithdrawSavedLocally", "LeaveRequest", leaveId.ToString());
    }

    public async Task RespondAsync(Guid leaveId, string remarks)
    {
        var req = new LeaveRespondRequest { ResponseIntentId = Guid.NewGuid(), Remarks = remarks.Trim(), DeviceActionUtc = DateTime.UtcNow };
        await _outbox.EnqueueAsync(EnterpriseOperations.LeaveRespond, EnterpriseOperations.LeaveOwner, leaveId, req, LocalizationManager.T("Leave_OutboxRespond"));
        await _audit.AuditAsync(PermissionModules.Leave, "ClarificationReplySavedLocally", "LeaveRequest", leaveId.ToString());
    }

    // ------------------------------------------------------------------ approvals

    /// <summary>Stores a decision INTENT. It becomes final only when the server confirms it (sync).</summary>
    public async Task<Guid> DecideAsync(LeaveRequestDto leave, LeaveDecision decision, string remarks)
    {
        var req = new LeaveDecisionRequest { DecisionIntentId = Guid.NewGuid(), Decision = decision, Remarks = remarks.Trim(), DeviceDecisionUtc = DateTime.UtcNow };
        await _outbox.EnqueueAsync(EnterpriseOperations.LeaveDecision, EnterpriseOperations.LeaveOwner, leave.LeaveRequestId, req,
            LocalizationManager.F("Leave_OutboxDecision", LocalizationManager.T("LeaveDecision_" + decision), leave.EmployeeName));
        await _audit.AuditAsync(PermissionModules.Leave, "DecisionIntentSaved", "LeaveRequest", leave.LeaveRequestId.ToString(),
            metadata: new Dictionary<string, string?> { ["decision"] = decision.ToString(), ["decisionIntentId"] = req.DecisionIntentId.ToString() });
        return req.DecisionIntentId;
    }

    public async Task<IReadOnlyDictionary<Guid, LeaveDecisionIntent>> DecisionIntentsAsync()
    {
        var conn = await _db.GetAsync();
        var items = await conn.Table<OutboxItem>().Where(o => o.Operation == EnterpriseOperations.LeaveDecision).ToListAsync();
        var result = new Dictionary<Guid, LeaveDecisionIntent>();
        foreach (var i in items.OrderBy(i => i.Sequence))
        {
            LeaveDecisionRequest? req;
            try { req = JsonSerializer.Deserialize<LeaveDecisionRequest>(i.PayloadJson, ApiClient.Json); }
            catch (JsonException) { continue; }
            if (req == null) continue;
            var state = LeaveFormLogic.StateOf(OutboxStateMachine.IsServerConfirmed(i.Status), i.Attempts, i.PermanentError || i.Status == SyncStatus.UploadError);
            result[i.OwnerId] = new LeaveDecisionIntent(i.OwnerId, req.DecisionIntentId, req.Decision, req.Remarks, state, i.LastError, i.CreatedUtc);
        }
        return result;
    }

    // ------------------------------------------------------------------ outbox upload (called by the sync engine)

    /// <summary>Sends one leave outbox row. Returns a remark to show in Pending Uploads (or null).</summary>
    public async Task<string?> SendAsync(OutboxItem item, CancellationToken ct)
    {
        var id = item.OwnerId.ToString();
        switch (item.Operation)
        {
            case EnterpriseOperations.LeaveCreate:
            {
                var r = await _api.PostJsonAsync<LeaveSubmitResult>(ApiRoutes.Leave.Create, item.PayloadJson, ct);
                var conn = await _db.GetAsync();
                var row = await conn.FindAsync<LocalLeave>(item.OwnerId);
                if (row != null && r != null)
                {
                    row.ServerStatus = r.Status;
                    if (r.ToDateLocal > DateTime.MinValue) row.ToDateLocal = r.ToDateLocal; // the server's computation wins
                    row.DayCount = r.WorkingDayCount ?? r.DayCount ?? row.DayCount;
                    row.DurationMinutes = r.DurationMinutes ?? row.DurationMinutes;
                    row.AttachmentRequired = r.AttachmentRequired;
                    row.ServerUpdatedUtc = DateTime.UtcNow;
                    await conn.UpdateAsync(row);
                }
                return r?.Warnings is { Count: > 0 } w ? string.Join(", ", w) : null;
            }
            case EnterpriseOperations.LeaveAttachment:
            {
                var p = JsonSerializer.Deserialize<LeaveAttachmentOutboxPayload>(item.PayloadJson, ApiClient.Json)
                        ?? throw new InvalidDataException("Attachment payload unreadable");
                var conn = await _db.GetAsync();
                var a = await conn.FindAsync<LocalLeaveAttachment>(p.AttachmentId);
                if (a == null || !File.Exists(a.EncryptedPath))
                    throw new ApiException(ApiErrorKind.Validation, LocalizationManager.T("Sync_EvidenceMissingLocally"), code: ErrorCodes.EvidenceUnknown);
                var key = await _keys.GetEvidenceKeyAsync();
                var plain = EvidenceCrypto.Decrypt(await File.ReadAllBytesAsync(a.EncryptedPath, ct), key, a.AttachmentId.ToByteArray());
                try
                {
                    if (!string.Equals(EvidenceCrypto.Sha256Hex(plain), a.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Local attachment is corrupted (hash mismatch).");
                    var fields = new Dictionary<string, string>
                    {
                        ["attachmentId"] = a.AttachmentId.ToString(),
                        ["fileName"] = a.FileName,
                        ["contentType"] = a.ContentType,
                        ["sha256"] = a.Sha256,
                        ["sizeBytes"] = a.SizeBytes.ToString(CultureInfo.InvariantCulture)
                    };
                    await _api.PostMultipartAsync<JsonElement>(ApiRoutes.Leave.Attachments.Replace("{id}", p.LeaveRequestId.ToString()), fields, plain,
                        a.ContentType, a.FileName, ct);
                }
                finally { Array.Clear(plain); }
                a.Uploaded = true;
                await conn.UpdateAsync(a);
                try { File.Delete(a.EncryptedPath); } catch (IOException) { }
                return null;
            }
            case EnterpriseOperations.LeaveWithdraw:
                await ApplyActionAsync(await _api.PostJsonAsync<LeaveActionResult>(ApiRoutes.Leave.Withdraw.Replace("{id}", id), item.PayloadJson, ct));
                return null;
            case EnterpriseOperations.LeaveRespond:
                await ApplyActionAsync(await _api.PostJsonAsync<LeaveActionResult>(ApiRoutes.Leave.Respond.Replace("{id}", id), item.PayloadJson, ct));
                return null;
            case EnterpriseOperations.LeaveDecision:
            {
                var r = await _api.PostJsonAsync<LeaveActionResult>(ApiRoutes.Leave.Decision.Replace("{id}", id), item.PayloadJson, ct);
                // Decided: drop it from the cached approvals list (the next refresh is authoritative anyway).
                var list = await GetApprovalsAsync();
                if (list.RemoveAll(l => l.LeaveRequestId == item.OwnerId) > 0) await PutCachedAsync(ApprovalsKey, list);
                return r == null ? null : LocalizationManager.F("Leave_ServerStatus", LocalizationManager.T("LeaveStatus_" + r.Status));
            }
            default:
                throw new ApiException(ApiErrorKind.Validation, $"Unknown operation {item.Operation}");
        }
    }

    private async Task ApplyActionAsync(LeaveActionResult? r)
    {
        if (r == null) return;
        var conn = await _db.GetAsync();
        var row = await conn.FindAsync<LocalLeave>(r.LeaveRequestId);
        if (row == null) return;
        row.ServerStatus = r.Status;
        row.ServerUpdatedUtc = DateTime.UtcNow;
        await conn.UpdateAsync(row);
    }

    /// <summary>Encrypted attachment copies left behind by finished/abandoned uploads are removed only once uploaded.</summary>
    public static void DeleteUploadedFiles(IEnumerable<LocalLeaveAttachment> rows)
    {
        foreach (var r in rows.Where(r => r.Uploaded))
            try { if (File.Exists(r.EncryptedPath)) File.Delete(r.EncryptedPath); } catch (IOException) { }
    }
}

/// <summary>A file chosen for a leave request (camera JPEG or picked PDF/JPEG) — kept in memory until saved encrypted.</summary>
public sealed record PickedAttachment(string FileName, string ContentType, byte[] Content);
