using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging;
using Orient.Application.Abstractions;
using Orient.Application.Common;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Access;
using Orient.Infrastructure.Audit;
using Orient.Infrastructure.Data;
using Orient.Infrastructure.Imaging;
using Orient.Infrastructure.Push;
using Orient.Infrastructure.Services;

namespace Orient.Infrastructure.Broadcasts;

/// <summary>Optional attachment of a new broadcast (JPEG/PNG/safe PDF, ≤ 10 MB).</summary>
public sealed record BroadcastAttachmentUpload(byte[] Bytes, string? FileName);

/// <summary>
/// Broadcasts (design §6). Actor = <see cref="CallerContext"/> (mobile session or portal via <see cref="ActorFactory.ForPortalAsync"/>).
/// Recipients are resolved server-side (<see cref="BroadcastTargeting"/>) and intersected with the sender's scope — a target
/// outside the scope is refused with 403 (never silently narrowed). "Delivered" means fetched by the app (DeliveredToApp);
/// push-provider acceptance is counted separately and is neither delivery nor read. Push is sent by the Workers' BroadcastJob.
/// </summary>
public sealed class BroadcastService(IDbConnectionFactory factory, ISettingsProvider settings, IClock clock, IAuditEventWriter audit,
    IEvidenceStorage storage, IPushSender push, ILogger<BroadcastService> logger)
{
    public const long MaxAttachmentBytes = 10L * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly string[] CreatePermissions = { Permissions.BroadcastCreateTeam, Permissions.BroadcastCreateDept, Permissions.BroadcastCreateAll };

    // ------------------------------------------------------------------ meta
    public async Task<BroadcastMetaResponse> MetaAsync(CallerContext caller, CancellationToken ct)
    {
        if (!caller.HasAny(CreatePermissions)) throw OrientApiException.Forbidden("A broadcast.create.* permission is required.");
        using var cn = await factory.OpenAsync(ct);
        var all = caller.Has(Permissions.BroadcastCreateAll);
        var allowed = await BroadcastTargeting.AllowedSetAsync(cn, null, caller.EmployeeId, caller.Permissions, ct);
        var categories = (await cn.QueryAsync<(int CategoryID, string Code, string NameEn, string? NameHi, byte DefaultPriority, bool IsEmergency)>(new CommandDefinition(
            "SELECT CategoryID, Code, NameEn, NameHi, DefaultPriority, IsEmergency FROM dbo.AppBroadcastCategory WHERE IsActive = 1 ORDER BY SortOrder, NameEn",
            cancellationToken: ct))).Select(c => new BroadcastCategoryDto
            {
                CategoryId = c.CategoryID, Code = c.Code, NameEn = c.NameEn, NameHi = c.NameHi, DefaultPriority = (BroadcastPriority)c.DefaultPriority, IsEmergency = c.IsEmergency
            }).ToList();
        var deptFilter = all ? "1 = 1" : """
            (d.DepartmentID = (SELECT s.DepartmentID FROM dbo.AppEmployee AS s WHERE s.EmployeeID = @me)
             OR EXISTS (SELECT 1 FROM dbo.AppUserScopeAssignment AS a WHERE a.EmployeeID = @me AND a.ScopeType = 'D' AND a.ScopeID = d.DepartmentID))
            """;
        var canDept = all || caller.Has(Permissions.BroadcastCreateDept);
        var departments = canDept ? (await cn.QueryAsync<SelectableItemDto>(new CommandDefinition($"""
            SELECT d.DepartmentID AS Id, d.DepartmentName AS Name, d.DepartmentNameHindi AS NameHi, d.DepartmentCode AS Code FROM dbo.AppDepartment AS d
            WHERE d.IsActive = 1 AND {deptFilter} ORDER BY d.DepartmentName
            """, new { me = caller.EmployeeId }, cancellationToken: ct))).ToList() : new List<SelectableItemDto>();
        var units = canDept ? (await cn.QueryAsync<SelectableItemDto>(new CommandDefinition($"""
            SELECT u.UnitID AS Id, u.UnitName AS Name, u.UnitNameHindi AS NameHi, u.UnitCode AS Code FROM dbo.AppUnit AS u
            WHERE u.IsActive = 1 AND ({(all ? "1 = 1" : "EXISTS (SELECT 1 FROM dbo.AppUserScopeAssignment AS a WHERE a.EmployeeID = @me AND a.ScopeType = 'U' AND a.ScopeID = u.UnitID)")})
            ORDER BY u.UnitName
            """, new { me = caller.EmployeeId }, cancellationToken: ct))).ToList() : new List<SelectableItemDto>();
        var roles = all ? (await cn.QueryAsync<SelectableItemDto>(new CommandDefinition(
            "SELECT RoleID AS Id, RoleName AS Name FROM dbo.AppRole WHERE IsActive = 1 ORDER BY RoleName", cancellationToken: ct))).ToList() : new List<SelectableItemDto>();
        var groups = (await cn.QueryAsync<SelectableItemDto>(new CommandDefinition("""
            SELECT GroupID AS Id, GroupName AS Name FROM dbo.AppBroadcastGroup
            WHERE IsActive = 1 AND (OwnerEmployeeID IS NULL OR OwnerEmployeeID = @me OR IsShared = 1) ORDER BY GroupName
            """, new { me = caller.EmployeeId }, cancellationToken: ct))).ToList();
        var employees = allowed is null
            ? (await cn.QueryAsync<SelectableItemDto>(new CommandDefinition("""
                SELECT TOP (2000) EmployeeID AS Id, FullName AS Name, FullNameHindi AS NameHi, EmployeeCode AS Code FROM dbo.AppEmployee
                WHERE IsActive = 1 AND EmployeeID <> @me ORDER BY FullName
                """, new { me = caller.EmployeeId }, cancellationToken: ct))).ToList()
            : allowed.Count == 0 ? new List<SelectableItemDto>()
            : (await cn.QueryAsync<SelectableItemDto>(new CommandDefinition("""
                SELECT EmployeeID AS Id, FullName AS Name, FullNameHindi AS NameHi, EmployeeCode AS Code FROM dbo.AppEmployee
                WHERE IsActive = 1 AND EmployeeID IN @ids ORDER BY FullName
                """, new { ids = allowed.Take(2000).ToList() }, cancellationToken: ct))).ToList();
        return new BroadcastMetaResponse
        {
            Categories = categories, AllowedTargetKinds = BroadcastTargeting.AllowedKinds(caller.Permissions), Departments = departments, Units = units, Roles = roles,
            Groups = groups, Employees = employees,
            CanSchedule = caller.Has(Permissions.BroadcastSchedule) && await settings.GetBoolAsync(SettingKeys.BroadcastAllowScheduling, true, caller.EmployeeId, ct),
            DefaultPriority = (BroadcastPriority)Math.Clamp(await settings.GetIntAsync(SettingKeys.BroadcastDefaultPriority, 1, caller.EmployeeId, ct), 1, 3),
            DefaultRequireAck = await settings.GetBoolAsync(SettingKeys.BroadcastAcknowledgmentRequired, false, caller.EmployeeId, ct)
        };
    }

    // ------------------------------------------------------------------ create
    private sealed class MasterRow
    {
        public Guid BroadcastID { get; set; }
        public int SenderEmployeeID { get; set; }
        public byte Status { get; set; }
        public int? ResolvedRecipientCount { get; set; }
        public DateTime? ScheduledUtc { get; set; }
        public DateTime CreatedUtc { get; set; }
    }

    public async Task<BroadcastCreateResult> CreateAsync(CallerContext caller, BroadcastCreateRequest req, BroadcastAttachmentUpload? attachment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        if (!caller.HasAny(CreatePermissions)) throw OrientApiException.Forbidden("A broadcast.create.* permission is required.");
        if (!await settings.GetBoolAsync(SettingKeys.BroadcastEnabled, true, caller.EmployeeId, ct))
            throw OrientApiException.Forbidden("Broadcasts are disabled.");
        var now = clock.UtcNow;
        var v = new Application.Validation.ValidationBuilder();
        if (req.BroadcastId == Guid.Empty) v.Add("broadcastId", "Is required.");
        var title = req.Title?.Trim() ?? "";
        var body = req.Body?.Trim() ?? "";
        if (title.Length is < 1 or > 200) v.Add("title", "1–200 characters.");
        if (body.Length is < 1 or > 4000) v.Add("body", "1–4000 characters.");
        if (!Enum.IsDefined(req.Priority)) v.Add("priority", "Must be 1, 2 or 3.");
        if (req.Targets is null || req.Targets.Count == 0) v.Add("targets", "At least one target is required.");
        else if (req.Targets.Count > 50) v.Add("targets", "At most 50 targets.");
        var scheduled = req.ScheduledUtc is { } s && s > now.AddMinutes(1) ? s : (DateTime?)null;
        if (req.ExpiresUtc is { } exp && exp <= (scheduled ?? now)) v.Add("expiresUtc", "Must be after the send time.");
        v.ThrowIfAny();
        if (scheduled is not null)
        {
            if (!caller.Has(Permissions.BroadcastSchedule)) throw OrientApiException.Forbidden("Permission broadcast.schedule is required to schedule.");
            if (!await settings.GetBoolAsync(SettingKeys.BroadcastAllowScheduling, true, caller.EmployeeId, ct)) throw OrientApiException.Forbidden("Scheduling is disabled.");
            if (scheduled > now.AddDays(90)) throw OrientApiException.Validation("scheduledUtc", "At most 90 days ahead.");
        }

        using (var cn0 = await factory.OpenAsync(ct))
        {
            var existing = await cn0.QuerySingleOrDefaultAsync<MasterRow>(new CommandDefinition(
                "SELECT BroadcastID, SenderEmployeeID, Status, ResolvedRecipientCount, ScheduledUtc, CreatedUtc FROM dbo.AppBroadcastMaster WHERE BroadcastID = @id",
                new { id = req.BroadcastId }, cancellationToken: ct));
            if (existing is not null) return Replay(existing, caller);
        }

        // attachment checks before anything is written
        string? attPath = null, attSha = null, attType = null;
        if (attachment is { Bytes.Length: > 0 })
        {
            if (attachment.Bytes.Length > MaxAttachmentBytes) throw new OrientApiException(413, ErrorCodes.EvidenceTooLarge, "The attachment exceeds 10 MB.");
            var type = ImageAnalyzer.DetectType(attachment.Bytes);
            if (type is DetectedFileType.Jpeg or DetectedFileType.Png)
            {
                if (!ImageAnalyzer.Inspect(attachment.Bytes, 1600).IsValid) throw new OrientApiException(400, ErrorCodes.EvidenceInvalidFile, "The image could not be decoded.");
            }
            else if (type != DetectedFileType.Pdf || !ImageAnalyzer.IsPdfSafe(attachment.Bytes))
                throw new OrientApiException(400, ErrorCodes.EvidenceInvalidFile, "Attachments must be JPEG, PNG or a PDF without active content.");
            attType = type switch { DetectedFileType.Jpeg => "image/jpeg", DetectedFileType.Png => "image/png", _ => "application/pdf" };
            attSha = Convert.ToHexString(SHA256.HashData(attachment.Bytes)).ToLowerInvariant();
            using var ms = new MemoryStream(attachment.Bytes, writable: false);
            var stored = await storage.SaveNamedAsync(Path.Combine("broadcast", now.ToString("yyyy", CultureInfo.InvariantCulture), now.ToString("MM", CultureInfo.InvariantCulture)),
                req.BroadcastId.ToString("N") + (type switch { DetectedFileType.Jpeg => ".jpg", DetectedFileType.Png => ".png", _ => ".pdf" }), ms, ct);
            if (stored.Sha256 != attSha) throw new InvalidOperationException("Broadcast attachment write verification failed.");
            attPath = stored.RelativePath;
        }

        try
        {
            return await Db.InTransactionAsync(factory, async (cn, tx) =>
            {
                var category = await cn.ExecuteScalarAsync<int?>(new CommandDefinition(
                    "SELECT CategoryID FROM dbo.AppBroadcastCategory WHERE CategoryID = @id AND IsActive = 1", new { id = req.CategoryId }, tx, cancellationToken: ct))
                    ?? throw OrientApiException.Validation("categoryId", "Unknown or inactive category.");
                var res = await BroadcastTargeting.ResolveAsync(cn, tx, caller.EmployeeId, caller.Permissions, req.Targets!, ct);
                if (res.Invalid.Count > 0) throw OrientApiException.Validation("targets", string.Join(" ", res.Invalid));
                if (res.OutsideScope.Count > 0)
                {
                    // Written outside the business transaction: the refusal below rolls that transaction back, and the Denied audit must persist.
                    await audit.TryWriteAsync(AuditEventEntry.For(caller, AuditModules.Broadcast, "BroadcastTargetDenied", "Broadcast", req.BroadcastId.ToString(),
                        AuditEventCategory.Business, AuditEventResult.Denied, AuditEventSeverity.Warning) with { Metadata = new { outside = res.OutsideScope } }, ct);
                    throw new OrientApiException(403, ErrorCodes.Forbidden, "One or more targets are outside the employees you may send broadcasts to.",
                        extensions: new Dictionary<string, object?> { ["outsideScope"] = res.OutsideScope });
                }
                if (res.Recipients.Count == 0) throw OrientApiException.Validation("targets", "The targets do not contain any active employee.");
                var status = scheduled is null ? BroadcastStatus.Sent : BroadcastStatus.Scheduled;
                await cn.ExecuteAsync(new CommandDefinition("""
                    INSERT dbo.AppBroadcastMaster (BroadcastID, SenderEmployeeID, Title, Body, CategoryID, Priority, RequireAck, ScheduledUtc, ExpiresUtc, Status, TargetJson,
                                                   ResolvedRecipientCount, AttachmentPath, AttachmentSha256, AttachmentContentType, DeviceID, CreatedUtc, SentUtc)
                    VALUES (@id, @sender, @title, @body, @category, @priority, @ack, @scheduled, @expires, @status, @targets, @count, @attPath, @attSha, @attType, @device, @now, @sent)
                    """, new
                {
                    id = req.BroadcastId, sender = caller.EmployeeId, title, body, category, priority = (byte)req.Priority, ack = req.RequireAck || req.Priority == BroadcastPriority.Emergency,
                    scheduled, expires = req.ExpiresUtc, status = (byte)status, targets = JsonSerializer.Serialize(req.Targets, Json), count = res.Recipients.Count,
                    attPath, attSha = Db.Ansi(attSha, 64, true), attType = Db.Ansi(attType, 100), device = caller.IsMobileSession() ? caller.DeviceId : (Guid?)null, now,
                    sent = scheduled is null ? now : (DateTime?)null
                }, tx, cancellationToken: ct));
                if (scheduled is null) await InsertRecipientsAsync(cn, tx, req.BroadcastId, res.Recipients, push.Enabled, now, ct);
                await audit.WriteAsync(AuditEventEntry.For(caller, AuditModules.Broadcast, scheduled is null ? "BroadcastSent" : "BroadcastScheduled", "Broadcast",
                    req.BroadcastId.ToString()) with
                {
                    NewValue = new { title, categoryId = category, priority = req.Priority.ToString(), recipients = res.Recipients.Count, scheduledUtc = scheduled, targets = req.Targets },
                    DeviceEventTimeUtc = req.DeviceCreatedUtc == default ? null : req.DeviceCreatedUtc
                }, cn, tx, ct);
                return new BroadcastCreateResult
                {
                    BroadcastId = req.BroadcastId, AlreadyExisted = false, Status = status, ResolvedRecipientCount = res.Recipients.Count, ScheduledUtc = scheduled, ServerReceivedUtc = now
                };
            }, ct);
        }
        catch (Exception ex) when (Core.SqlErrorClassifier.IsUniqueViolation(ex))
        {
            using var cn = await factory.OpenAsync(ct);
            var existing = await cn.QuerySingleOrDefaultAsync<MasterRow>(new CommandDefinition(
                "SELECT BroadcastID, SenderEmployeeID, Status, ResolvedRecipientCount, ScheduledUtc, CreatedUtc FROM dbo.AppBroadcastMaster WHERE BroadcastID = @id",
                new { id = req.BroadcastId }, cancellationToken: ct));
            if (existing is null) throw;
            return Replay(existing, caller);
        }
        catch
        {
            if (attPath is not null) try { await storage.DeleteAsync(attPath, CancellationToken.None); } catch (Exception ex2) { logger.LogWarning(ex2, "Orphan broadcast attachment {Path}", attPath); }
            throw;
        }
    }

    private static BroadcastCreateResult Replay(MasterRow m, CallerContext caller)
    {
        if (m.SenderEmployeeID != caller.EmployeeId) throw OrientApiException.Conflict("A broadcast with this id already exists.");
        return new BroadcastCreateResult
        {
            BroadcastId = m.BroadcastID, AlreadyExisted = true, Status = (BroadcastStatus)m.Status, ResolvedRecipientCount = m.ResolvedRecipientCount ?? 0,
            ScheduledUtc = Db.Utc(m.ScheduledUtc), ServerReceivedUtc = Db.Utc(m.CreatedUtc)
        };
    }

    /// <summary>Inserts the resolved recipients and (when push is configured) one Pending push delivery per recipient device with a token.</summary>
    public static async Task InsertRecipientsAsync(IDbConnection cn, IDbTransaction tx, Guid broadcastId, IReadOnlyList<int> recipients, bool pushEnabled, DateTime now,
        CancellationToken ct)
    {
        foreach (var chunk in recipients.Chunk(500))
            await cn.ExecuteAsync(new CommandDefinition("""
                INSERT dbo.AppBroadcastRecipient (BroadcastID, EmployeeID, ResolvedUtc)
                SELECT @broadcastId, e.EmployeeID, @now FROM dbo.AppEmployee AS e
                WHERE e.EmployeeID IN @ids AND NOT EXISTS (SELECT 1 FROM dbo.AppBroadcastRecipient AS r WHERE r.BroadcastID = @broadcastId AND r.EmployeeID = e.EmployeeID)
                """, new { broadcastId, ids = chunk, now }, tx, cancellationToken: ct));
        if (!pushEnabled) return;
        await cn.ExecuteAsync(new CommandDefinition("""
            INSERT dbo.AppBroadcastDelivery (BroadcastID, EmployeeID, DeviceID, Channel, Attempt, Status, AttemptUtc, NextAttemptUtc, RetryCount)
            SELECT r.BroadcastID, r.EmployeeID, d.DeviceID, 'push', 1, 1, @now, @now, 0
            FROM dbo.AppBroadcastRecipient AS r
            JOIN dbo.AppDeviceRegistration AS d ON d.EmployeeID = r.EmployeeID AND d.Status = 1 AND d.PushToken IS NOT NULL AND LEN(d.PushToken) > 0
            WHERE r.BroadcastID = @broadcastId
              AND NOT EXISTS (SELECT 1 FROM dbo.AppBroadcastDelivery AS x WHERE x.BroadcastID = r.BroadcastID AND x.EmployeeID = r.EmployeeID AND x.Channel = 'push' AND x.DeviceID = d.DeviceID)
            """, new { broadcastId, now }, tx, cancellationToken: ct));
    }

    // ------------------------------------------------------------------ inbox / read / ack
    private sealed class InboxRow
    {
        public Guid BroadcastID { get; set; }
        public string Title { get; set; } = "";
        public string Body { get; set; } = "";
        public string Code { get; set; } = "";
        public string NameEn { get; set; } = "";
        public string? NameHi { get; set; }
        public byte Priority { get; set; }
        public bool RequireAck { get; set; }
        public string? SenderName { get; set; }
        public DateTime SentUtc { get; set; }
        public DateTime? ExpiresUtc { get; set; }
        public string? AttachmentPath { get; set; }
        public string? AttachmentContentType { get; set; }
        public DateTime? ReadUtc { get; set; }
        public DateTime? AckUtc { get; set; }
        public bool Delivered { get; set; }
    }

    public static Task<int> UnreadCountAsync(IDbConnection cn, int employeeId, CancellationToken ct) =>
        cn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM dbo.AppBroadcastRecipient AS r JOIN dbo.AppBroadcastMaster AS b ON b.BroadcastID = r.BroadcastID
            WHERE r.EmployeeID = @employeeId AND b.Status = 3 AND b.DeletedUtc IS NULL AND (b.ExpiresUtc IS NULL OR b.ExpiresUtc > SYSUTCDATETIME())
              AND NOT EXISTS (SELECT 1 FROM dbo.AppBroadcastReadReceipt AS rr WHERE rr.BroadcastID = r.BroadcastID AND rr.EmployeeID = r.EmployeeID)
            """, new { employeeId }, cancellationToken: ct));

    public async Task<BroadcastInboxResponse> InboxAsync(CallerContext caller, DateTime? since, CancellationToken ct)
    {
        if (!caller.Has(Permissions.BroadcastView)) throw OrientApiException.Forbidden("Permission broadcast.view is required.");
        var now = clock.UtcNow;
        using var cn = await factory.OpenAsync(ct);
        var rows = (await cn.QueryAsync<InboxRow>(new CommandDefinition("""
            SELECT TOP (500) b.BroadcastID, b.Title, b.Body, c.Code, c.NameEn, c.NameHi, b.Priority, b.RequireAck, s.FullName AS SenderName, b.SentUtc, b.ExpiresUtc,
                   b.AttachmentPath, b.AttachmentContentType, rr.ReadUtc, ak.AckUtc,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.AppBroadcastDelivery AS d WHERE d.BroadcastID = r.BroadcastID AND d.EmployeeID = r.EmployeeID AND d.Status = 4)
                             THEN 1 ELSE 0 END AS BIT) AS Delivered
            FROM dbo.AppBroadcastRecipient AS r
            JOIN dbo.AppBroadcastMaster AS b ON b.BroadcastID = r.BroadcastID
            JOIN dbo.AppBroadcastCategory AS c ON c.CategoryID = b.CategoryID
            LEFT JOIN dbo.AppEmployee AS s ON s.EmployeeID = b.SenderEmployeeID
            LEFT JOIN dbo.AppBroadcastReadReceipt AS rr ON rr.BroadcastID = r.BroadcastID AND rr.EmployeeID = r.EmployeeID
            LEFT JOIN dbo.AppBroadcastAcknowledgment AS ak ON ak.BroadcastID = r.BroadcastID AND ak.EmployeeID = r.EmployeeID
            WHERE r.EmployeeID = @me AND b.Status IN (3, 5) AND b.DeletedUtc IS NULL AND b.SentUtc IS NOT NULL
              AND (@since IS NULL OR b.SentUtc >= @since OR (b.RequireAck = 1 AND ak.AckUtc IS NULL AND b.Status = 3))
              AND (b.ExpiresUtc IS NULL OR b.ExpiresUtc > @now OR ak.AckUtc IS NULL AND b.RequireAck = 1)
            ORDER BY b.SentUtc DESC
            """, new { me = caller.EmployeeId, since, now }, cancellationToken: ct))).ToList();

        var undelivered = rows.Where(r => !r.Delivered).Select(r => r.BroadcastID).ToList();
        foreach (var id in undelivered) await MarkDeliveredAsync(cn, null, id, caller, now, ct);
        return new BroadcastInboxResponse
        {
            Items = rows.Select(r => new BroadcastInboxItemDto
            {
                BroadcastId = r.BroadcastID, Title = r.Title, Body = r.Body, CategoryCode = r.Code, CategoryName = r.NameEn, CategoryNameHi = r.NameHi,
                Priority = (BroadcastPriority)r.Priority, RequireAck = r.RequireAck, SenderName = r.SenderName, SentUtc = Db.Utc(r.SentUtc), ExpiresUtc = Db.Utc(r.ExpiresUtc),
                HasAttachment = r.AttachmentPath is not null, AttachmentContentType = r.AttachmentContentType, ReadUtc = Db.Utc(r.ReadUtc), AcknowledgedUtc = Db.Utc(r.AckUtc)
            }).ToList(),
            UnreadCount = await UnreadCountAsync(cn, caller.EmployeeId, ct),
            ServerTimeUtc = now
        };
    }

    /// <summary>One DeliveredToApp row per recipient (filtered unique index; a race is harmless).</summary>
    private static async Task MarkDeliveredAsync(IDbConnection cn, IDbTransaction? tx, Guid broadcastId, CallerContext caller, DateTime now, CancellationToken ct)
    {
        try
        {
            await cn.ExecuteAsync(new CommandDefinition("""
                IF NOT EXISTS (SELECT 1 FROM dbo.AppBroadcastDelivery WHERE BroadcastID = @broadcastId AND EmployeeID = @me AND Status = 4)
                    INSERT dbo.AppBroadcastDelivery (BroadcastID, EmployeeID, DeviceID, Channel, Attempt, Status, AttemptUtc, DeliveredUtc, RetryCount)
                    VALUES (@broadcastId, @me, @device, 'inbox', 1, 4, @now, @now, 0)
                """, new { broadcastId, me = caller.EmployeeId, device = caller.IsMobileSession() ? caller.DeviceId : (Guid?)null, now }, tx, cancellationToken: ct));
        }
        catch (Exception ex) when (Core.SqlErrorClassifier.IsUniqueViolation(ex)) { /* concurrent fetch already recorded it */ }
    }

    private static async Task EnsureRecipientAsync(IDbConnection cn, Guid broadcastId, int employeeId, CancellationToken ct)
    {
        var ok = await cn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM dbo.AppBroadcastRecipient AS r JOIN dbo.AppBroadcastMaster AS b ON b.BroadcastID = r.BroadcastID
            WHERE r.BroadcastID = @broadcastId AND r.EmployeeID = @employeeId AND b.DeletedUtc IS NULL
            """, new { broadcastId, employeeId }, cancellationToken: ct));
        if (ok == 0) throw OrientApiException.NotFound("Message not found.");
    }

    public async Task MarkReadAsync(CallerContext caller, Guid id, BroadcastReadRequest req, CancellationToken ct)
    {
        if (!caller.Has(Permissions.BroadcastView)) throw OrientApiException.Forbidden("Permission broadcast.view is required.");
        var now = clock.UtcNow;
        using var cn = await factory.OpenAsync(ct);
        await EnsureRecipientAsync(cn, id, caller.EmployeeId, ct);
        await MarkDeliveredAsync(cn, null, id, caller, now, ct);
        try
        {
            await cn.ExecuteAsync(new CommandDefinition("""
                IF NOT EXISTS (SELECT 1 FROM dbo.AppBroadcastReadReceipt WHERE BroadcastID = @id AND EmployeeID = @me)
                    INSERT dbo.AppBroadcastReadReceipt (BroadcastID, EmployeeID, ReadUtc, DeviceID) VALUES (@id, @me, @readUtc, @device)
                """, new { id, me = caller.EmployeeId, readUtc = Plausible(req?.ReadUtc, now), device = caller.IsMobileSession() ? caller.DeviceId : (Guid?)null },
                cancellationToken: ct));
        }
        catch (Exception ex) when (Core.SqlErrorClassifier.IsUniqueViolation(ex)) { /* idempotent */ }
    }

    /// <summary>Device times are kept as reported (offline / delayed) unless absurd (in the future or before 2020).</summary>
    private static DateTime? Plausible(DateTime? deviceUtc, DateTime now) =>
        deviceUtc is { } d && d <= now.AddMinutes(10) && d.Year >= 2020 ? d : null;

    public async Task<bool> AcknowledgeAsync(CallerContext caller, Guid id, BroadcastAckRequest req, CancellationToken ct)
    {
        if (!caller.Has(Permissions.BroadcastView)) throw OrientApiException.Forbidden("Permission broadcast.view is required.");
        if (req is null || req.AckId == Guid.Empty) throw OrientApiException.Validation("ackId", "Is required.");
        var now = clock.UtcNow;
        using var cn = await factory.OpenAsync(ct);
        var byAckId = await cn.RowOrNullAsync<(Guid BroadcastID, int EmployeeID)>(new CommandDefinition(
            "SELECT BroadcastID, EmployeeID FROM dbo.AppBroadcastAcknowledgment WHERE AckID = @ackId", new { ackId = req.AckId }, cancellationToken: ct));
        if (byAckId is { } prior)
        {
            if (prior.BroadcastID != id || prior.EmployeeID != caller.EmployeeId) throw OrientApiException.Conflict("This acknowledgment id was already used.");
            return true;
        }
        await EnsureRecipientAsync(cn, id, caller.EmployeeId, ct);
        var already = await cn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM dbo.AppBroadcastAcknowledgment WHERE BroadcastID = @id AND EmployeeID = @me", new { id, me = caller.EmployeeId }, cancellationToken: ct)) > 0;
        if (already) return true;
        await MarkDeliveredAsync(cn, null, id, caller, now, ct);
        var device = caller.IsMobileSession() ? caller.DeviceId : (Guid?)null;
        var ackUtc = Plausible(req.AckUtc, now);
        try
        {
            await cn.ExecuteAsync(new CommandDefinition("""
                IF NOT EXISTS (SELECT 1 FROM dbo.AppBroadcastReadReceipt WHERE BroadcastID = @id AND EmployeeID = @me)
                    INSERT dbo.AppBroadcastReadReceipt (BroadcastID, EmployeeID, ReadUtc, DeviceID) VALUES (@id, @me, @ackUtc, @device);
                INSERT dbo.AppBroadcastAcknowledgment (BroadcastID, EmployeeID, AckID, AckUtc, DeviceID) VALUES (@id, @me, @ackId, @ackUtc, @device);
                """, new { id, me = caller.EmployeeId, ackId = req.AckId, ackUtc, device }, cancellationToken: ct));
        }
        catch (Exception ex) when (Core.SqlErrorClassifier.IsUniqueViolation(ex)) { return true; }
        await audit.TryWriteAsync(AuditEventEntry.For(caller, AuditModules.Broadcast, "BroadcastAcknowledged", "Broadcast", id.ToString()) with
        {
            DeviceEventTimeUtc = ackUtc, OfflineEventFlag = ackUtc is { } a && now - a > TimeSpan.FromMinutes(5)
        }, ct);
        return false;
    }

    public async Task<StoredFile> AttachmentAsync(CallerContext caller, Guid id, CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        var b = await cn.RowOrNullAsync<(int SenderEmployeeID, string? AttachmentPath, string? AttachmentSha256, string? AttachmentContentType, DateTime CreatedUtc)>(new CommandDefinition(
            "SELECT SenderEmployeeID, AttachmentPath, AttachmentSha256, AttachmentContentType, CreatedUtc FROM dbo.AppBroadcastMaster WHERE BroadcastID = @id AND DeletedUtc IS NULL",
            new { id }, cancellationToken: ct));
        var allowed = b is { } x && (x.SenderEmployeeID == caller.EmployeeId || caller.Has(Permissions.BroadcastAdmin)
            || (caller.Has(Permissions.BroadcastView) && await cn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM dbo.AppBroadcastRecipient WHERE BroadcastID = @id AND EmployeeID = @me", new { id, me = caller.EmployeeId }, cancellationToken: ct)) > 0));
        if (!allowed || b!.Value.AttachmentPath is not { } path || !storage.Exists(path)) throw OrientApiException.NotFound("Attachment not found.");
        var ext = Path.GetExtension(path);
        return new StoredFile(storage.OpenRead(path), b.Value.AttachmentContentType ?? "application/octet-stream", b.Value.AttachmentSha256?.Trim(), "attachment" + ext,
            Db.Utc(b.Value.CreatedUtc));
    }

    // ------------------------------------------------------------------ sent / report
    private sealed class SentRow
    {
        public Guid BroadcastID { get; set; }
        public string Title { get; set; } = "";
        public string NameEn { get; set; } = "";
        public byte Priority { get; set; }
        public byte Status { get; set; }
        public bool RequireAck { get; set; }
        public string? SenderName { get; set; }
        public int SenderEmployeeID { get; set; }
        public DateTime CreatedUtc { get; set; }
        public DateTime? ScheduledUtc { get; set; }
        public DateTime? SentUtc { get; set; }
        public DateTime? ExpiresUtc { get; set; }
        public int Recipients { get; set; }
        public int Accepted { get; set; }
        public int Delivered { get; set; }
        public int ReadCount { get; set; }
        public int Acked { get; set; }
        public int Failed { get; set; }
        public string Body { get; set; } = "";
        public string TargetJson { get; set; } = "[]";
    }

    private const string SentSelect = """
        SELECT b.BroadcastID, b.Title, c.NameEn, b.Priority, b.Status, b.RequireAck, s.FullName AS SenderName, b.SenderEmployeeID, b.CreatedUtc, b.ScheduledUtc, b.SentUtc,
               b.ExpiresUtc, b.Body, b.TargetJson,
               (SELECT COUNT(*) FROM dbo.AppBroadcastRecipient AS r WHERE r.BroadcastID = b.BroadcastID) AS Recipients,
               (SELECT COUNT(DISTINCT d.EmployeeID) FROM dbo.AppBroadcastDelivery AS d WHERE d.BroadcastID = b.BroadcastID AND d.Channel = 'push' AND d.Status = 2) AS Accepted,
               (SELECT COUNT(*) FROM dbo.AppBroadcastDelivery AS d WHERE d.BroadcastID = b.BroadcastID AND d.Status = 4) AS Delivered,
               (SELECT COUNT(*) FROM dbo.AppBroadcastReadReceipt AS rr WHERE rr.BroadcastID = b.BroadcastID) AS ReadCount,
               (SELECT COUNT(*) FROM dbo.AppBroadcastAcknowledgment AS ak WHERE ak.BroadcastID = b.BroadcastID) AS Acked,
               (SELECT COUNT(*) FROM dbo.AppBroadcastRecipient AS r WHERE r.BroadcastID = b.BroadcastID
                   AND NOT EXISTS (SELECT 1 FROM dbo.AppBroadcastDelivery AS d WHERE d.BroadcastID = r.BroadcastID AND d.EmployeeID = r.EmployeeID AND d.Status IN (2, 4))
                   AND EXISTS (SELECT 1 FROM dbo.AppBroadcastDelivery AS d WHERE d.BroadcastID = r.BroadcastID AND d.EmployeeID = r.EmployeeID AND d.Status = 3 AND d.NextAttemptUtc IS NULL)) AS Failed
        FROM dbo.AppBroadcastMaster AS b
        JOIN dbo.AppBroadcastCategory AS c ON c.CategoryID = b.CategoryID
        LEFT JOIN dbo.AppEmployee AS s ON s.EmployeeID = b.SenderEmployeeID
        """;

    private static BroadcastSentItemDto MapSent(SentRow r) => new()
    {
        BroadcastId = r.BroadcastID, Title = r.Title, CategoryName = r.NameEn, Priority = (BroadcastPriority)r.Priority, Status = (BroadcastStatus)r.Status,
        RequireAck = r.RequireAck, SenderName = r.SenderName, CreatedUtc = Db.Utc(r.CreatedUtc), ScheduledUtc = Db.Utc(r.ScheduledUtc), SentUtc = Db.Utc(r.SentUtc),
        ExpiresUtc = Db.Utc(r.ExpiresUtc),
        Counts = new BroadcastCountsDto
        {
            Recipients = r.Recipients, AcceptedByProvider = r.Accepted, Delivered = r.Delivered, Read = r.ReadCount, Acknowledged = r.Acked, Failed = r.Failed,
            Pending = Math.Max(0, r.Recipients - r.Delivered - r.Failed)
        }
    };

    public async Task<IReadOnlyList<BroadcastSentItemDto>> SentAsync(CallerContext caller, int take, CancellationToken ct)
    {
        if (!caller.Has(Permissions.BroadcastReports)) throw OrientApiException.Forbidden("Permission broadcast.reports is required.");
        using var cn = await factory.OpenAsync(ct);
        var rows = await cn.QueryAsync<SentRow>(new CommandDefinition(SentSelect.Replace("SELECT b.BroadcastID", "SELECT TOP (@take) b.BroadcastID") + """
             WHERE b.DeletedUtc IS NULL AND (@admin = 1 OR b.SenderEmployeeID = @me) ORDER BY b.CreatedUtc DESC
            """, new { take = Math.Clamp(take, 1, 500), admin = caller.Has(Permissions.BroadcastAdmin), me = caller.EmployeeId }, cancellationToken: ct));
        return rows.Select(MapSent).ToList();
    }

    public async Task<BroadcastReportResponse> ReportAsync(CallerContext caller, Guid id, CancellationToken ct)
    {
        if (!caller.Has(Permissions.BroadcastReports)) throw OrientApiException.Forbidden("Permission broadcast.reports is required.");
        using var cn = await factory.OpenAsync(ct);
        var r = await cn.QuerySingleOrDefaultAsync<SentRow>(new CommandDefinition(SentSelect + " WHERE b.BroadcastID = @id AND b.DeletedUtc IS NULL", new { id }, cancellationToken: ct));
        if (r is null || (r.SenderEmployeeID != caller.EmployeeId && !caller.Has(Permissions.BroadcastAdmin))) throw OrientApiException.NotFound("Broadcast not found.");
        var recipients = (await cn.QueryAsync<(int EmployeeID, string EmployeeCode, string FullName, string? DepartmentName, byte? BestStatus, DateTime? LastAttemptUtc,
            DateTime? DeliveredUtc, DateTime? ReadUtc, DateTime? AckUtc, string? LastError)>(new CommandDefinition("""
            SELECT e.EmployeeID, e.EmployeeCode, e.FullName, d.DepartmentName,
                   (SELECT MAX(CASE x.Status WHEN 4 THEN 4 WHEN 2 THEN 3 WHEN 3 THEN 2 ELSE 1 END) FROM dbo.AppBroadcastDelivery AS x
                    WHERE x.BroadcastID = r.BroadcastID AND x.EmployeeID = r.EmployeeID) AS BestStatus,
                   (SELECT MAX(x.AttemptUtc) FROM dbo.AppBroadcastDelivery AS x WHERE x.BroadcastID = r.BroadcastID AND x.EmployeeID = r.EmployeeID) AS LastAttemptUtc,
                   (SELECT MIN(x.DeliveredUtc) FROM dbo.AppBroadcastDelivery AS x WHERE x.BroadcastID = r.BroadcastID AND x.EmployeeID = r.EmployeeID AND x.Status = 4) AS DeliveredUtc,
                   rr.ReadUtc, ak.AckUtc,
                   (SELECT TOP (1) x.ProviderResponse FROM dbo.AppBroadcastDelivery AS x WHERE x.BroadcastID = r.BroadcastID AND x.EmployeeID = r.EmployeeID AND x.Status = 3
                    ORDER BY x.AttemptUtc DESC) AS LastError
            FROM dbo.AppBroadcastRecipient AS r JOIN dbo.AppEmployee AS e ON e.EmployeeID = r.EmployeeID
            LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
            LEFT JOIN dbo.AppBroadcastReadReceipt AS rr ON rr.BroadcastID = r.BroadcastID AND rr.EmployeeID = r.EmployeeID
            LEFT JOIN dbo.AppBroadcastAcknowledgment AS ak ON ak.BroadcastID = r.BroadcastID AND ak.EmployeeID = r.EmployeeID
            WHERE r.BroadcastID = @id ORDER BY e.FullName
            """, new { id }, cancellationToken: ct)))
            .Select(x => new BroadcastRecipientStatusDto
            {
                EmployeeId = x.EmployeeID, EmployeeCode = x.EmployeeCode, FullName = x.FullName, Department = x.DepartmentName,
                DeliveryStatus = x.BestStatus switch { 4 => BroadcastDeliveryStatus.DeliveredToApp, 3 => BroadcastDeliveryStatus.AcceptedByProvider, 2 => BroadcastDeliveryStatus.Failed, _ => BroadcastDeliveryStatus.Pending },
                LastAttemptUtc = Db.Utc(x.LastAttemptUtc), DeliveredUtc = Db.Utc(x.DeliveredUtc), ReadUtc = Db.Utc(x.ReadUtc), AcknowledgedUtc = Db.Utc(x.AckUtc), LastError = x.LastError
            }).ToList();
        IReadOnlyList<BroadcastTargetDto> targets;
        try { targets = JsonSerializer.Deserialize<List<BroadcastTargetDto>>(r.TargetJson, Json) ?? new List<BroadcastTargetDto>(); }
        catch (JsonException) { targets = Array.Empty<BroadcastTargetDto>(); }
        return new BroadcastReportResponse { Broadcast = MapSent(r), Body = r.Body, Targets = targets, Recipients = recipients };
    }

    // ------------------------------------------------------------------ push token
    public async Task SetPushTokenAsync(CallerContext caller, PushTokenRequest req, CancellationToken ct)
    {
        if (!caller.IsMobileSession()) throw OrientApiException.Forbidden("A device session is required.");
        var token = req?.PushToken?.Trim() ?? "";
        if (token.Length > 512) throw OrientApiException.Validation("pushToken", "At most 512 characters.");
        if (!string.Equals(req?.Provider ?? "fcm", "fcm", StringComparison.OrdinalIgnoreCase)) throw OrientApiException.Validation("provider", "Only fcm is supported.");
        using var cn = await factory.OpenAsync(ct);
        var n = await cn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.AppDeviceRegistration SET PushToken = @token, PushTokenUpdatedUtc = SYSUTCDATETIME(), UpdatedUtc = SYSUTCDATETIME()
            WHERE DeviceID = @device AND EmployeeID = @me
            """, new { token = token.Length == 0 ? null : token, device = caller.DeviceId, me = caller.EmployeeId }, cancellationToken: ct));
        if (n == 0) throw OrientApiException.NotFound("Device not found.");
    }
}
