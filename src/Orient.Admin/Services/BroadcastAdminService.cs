using System.Globalization;
using System.Text;
using Dapper;
using Orient.Admin.Data;
using Orient.Admin.Infrastructure;
using Orient.Admin.Security;
using Orient.Application.Common;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Access;
using Orient.Infrastructure.Audit;
using Orient.Infrastructure.Broadcasts;

namespace Orient.Admin.Services;

public sealed class BroadcastForm
{
    public Guid BroadcastId { get; set; }
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public int CategoryId { get; set; }
    public byte Priority { get; set; } = 1;
    public bool RequireAck { get; set; }
    /// <summary>Local date-time (organisation time zone); empty = send now.</summary>
    public DateTime? ScheduleLocal { get; set; }
    public DateTime? ExpiresLocal { get; set; }
    public bool TargetAll { get; set; }
    public List<int>? UnitIds { get; set; }
    public List<int>? DepartmentIds { get; set; }
    public List<int>? RoleIds { get; set; }
    public List<int>? EmployeeIds { get; set; }
    public List<int>? GroupIds { get; set; }
}

public sealed class BroadcastGroupRow
{
    public int GroupID { get; set; }
    public string GroupName { get; set; } = "";
    public string? Description { get; set; }
    public int? OwnerEmployeeID { get; set; }
    public string? OwnerName { get; set; }
    public bool IsShared { get; set; }
    public int Members { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>
/// Portal side of broadcasts (design §6): creation through the shared <see cref="BroadcastService.CreateAsync"/> (targets resolved and
/// checked against the sender's scope server-side — a target outside the scope is refused, never narrowed), cancel / expire,
/// saved recipient groups and the CSV export of a report.
/// </summary>
public sealed class BroadcastAdminService(Db db, BroadcastService broadcasts, PortalActor actor, PortalAudit audit, PortalTime time, IAuditEventWriter events)
{
    public const long MaxAttachmentBytes = BroadcastService.MaxAttachmentBytes;

    public static IReadOnlyList<BroadcastTargetDto> Targets(BroadcastForm f)
    {
        var t = new List<BroadcastTargetDto>();
        if (f.TargetAll) t.Add(new BroadcastTargetDto { Kind = BroadcastTargetKinds.All });
        void Add(string kind, List<int>? ids) { if (ids is { Count: > 0 }) t.Add(new BroadcastTargetDto { Kind = kind, Ids = ids.Distinct().ToList() }); }
        Add(BroadcastTargetKinds.Units, f.UnitIds);
        Add(BroadcastTargetKinds.Departments, f.DepartmentIds);
        Add(BroadcastTargetKinds.Roles, f.RoleIds);
        Add(BroadcastTargetKinds.Employees, f.EmployeeIds);
        Add(BroadcastTargetKinds.Groups, f.GroupIds);
        return t;
    }

    public async Task<BroadcastCreateResult> CreateAsync(BroadcastForm f, byte[]? attachment, string? fileName, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        var req = new BroadcastCreateRequest
        {
            BroadcastId = f.BroadcastId == Guid.Empty ? Guid.NewGuid() : f.BroadcastId, Title = f.Title ?? "", Body = f.Body ?? "", CategoryId = f.CategoryId,
            Priority = (BroadcastPriority)f.Priority, RequireAck = f.RequireAck,
            ScheduledUtc = f.ScheduleLocal is { } s ? time.ToUtc(s) : null, ExpiresUtc = f.ExpiresLocal is { } e ? time.ToUtc(e) : null,
            Targets = Targets(f), DeviceCreatedUtc = DateTime.UtcNow
        };
        return await broadcasts.CreateAsync(caller, req, attachment is { Length: > 0 } ? new BroadcastAttachmentUpload(attachment, fileName) : null, ct);
    }

    /// <summary>Cancel a scheduled broadcast (status Scheduled → Cancelled) or expire a sent one (Sent → Expired). broadcast.admin or the sender.</summary>
    public async Task ChangeStatusAsync(Guid id, bool cancel, string reason, CancellationToken ct)
    {
        reason = (reason ?? "").Trim();
        if (reason.Length < 3) throw new ReviewException("A reason is required.");
        var caller = await actor.GetAsync(ct);
        await db.InTransactionAsync(async (cn, tx) =>
        {
            var b = await cn.QuerySingleOrDefaultAsync<(int SenderEmployeeID, byte Status, DateTime? ExpiresUtc)>(new CommandDefinition(
                "SELECT SenderEmployeeID, Status, ExpiresUtc FROM dbo.AppBroadcastMaster WITH (UPDLOCK) WHERE BroadcastID = @id AND DeletedUtc IS NULL", new { id }, tx, cancellationToken: ct));
            if (b == default || (b.SenderEmployeeID != caller.EmployeeId && !caller.Has(Permissions.BroadcastAdmin))) throw new ReviewException("Broadcast not found.");
            var from = (BroadcastStatus)b.Status;
            if (cancel && from != BroadcastStatus.Scheduled) throw new ReviewException("Only a scheduled broadcast can be cancelled.");
            if (!cancel && from != BroadcastStatus.Sent) throw new ReviewException("Only a sent broadcast can be expired.");
            var to = cancel ? BroadcastStatus.Cancelled : BroadcastStatus.Expired;
            await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.AppBroadcastMaster SET Status = @to, ExpiresUtc = CASE WHEN @expire = 1 AND (ExpiresUtc IS NULL OR ExpiresUtc > SYSUTCDATETIME()) THEN SYSUTCDATETIME() ELSE ExpiresUtc END
WHERE BroadcastID = @id AND Status = @from", new { to = (byte)to, from = b.Status, expire = !cancel, id }, tx, cancellationToken: ct));
            await events.WriteAsync(AuditEventEntry.For(caller, AuditModules.Broadcast, cancel ? "BroadcastCancelled" : "BroadcastExpired", "Broadcast", id.ToString(),
                AuditEventCategory.Business, severity: AuditEventSeverity.Warning) with
            {
                OldValue = new { status = from.ToString() }, NewValue = new { status = to.ToString() }, Metadata = new { reason, channel = "portal" }
            }, cn, tx, ct);
        }, ct);
    }

    public async Task<string> ReportCsvAsync(Guid id, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        var r = await broadcasts.ReportAsync(caller, id, ct);
        var sb = new StringBuilder();
        sb.AppendLine("Broadcast," + Csv(r.Broadcast.Title));
        sb.AppendLine($"Recipients,{r.Broadcast.Counts.Recipients},Delivered (fetched by app),{r.Broadcast.Counts.Delivered},Read,{r.Broadcast.Counts.Read},Acknowledged,{r.Broadcast.Counts.Acknowledged},Failed,{r.Broadcast.Counts.Failed},Pending,{r.Broadcast.Counts.Pending},Accepted by push provider (not delivery),{r.Broadcast.Counts.AcceptedByProvider}");
        sb.AppendLine("EmployeeCode,Name,Department,DeliveryStatus,LastAttempt,Delivered,Read (device time),Acknowledged (device time),LastError");
        foreach (var x in r.Recipients)
            sb.AppendLine(string.Join(",", Csv(x.EmployeeCode), Csv(x.FullName), Csv(x.Department), Csv(Labels.Delivery(x.DeliveryStatus)), Csv(time.Format(x.LastAttemptUtc)),
                Csv(time.Format(x.DeliveredUtc)), Csv(time.Format(x.ReadUtc)), Csv(time.Format(x.AcknowledgedUtc)), Csv(x.LastError)));
        await audit.WriteAsync("BroadcastReportExported", "AppBroadcastMaster", id, null, new { Rows = r.Recipients.Count }, ct);
        return sb.ToString();
    }

    private static string Csv(string? s)
    {
        s ??= "";
        if (s.Length > 0 && s[0] is '=' or '+' or '-' or '@') s = "'" + s;   // spreadsheet formula injection
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }

    // ------------------------------------------------------------------ groups
    public async Task<IReadOnlyList<BroadcastGroupRow>> GroupsAsync(CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<BroadcastGroupRow>(new CommandDefinition(@"
SELECT g.GroupID, g.GroupName, g.Description, g.OwnerEmployeeID, o.FullName AS OwnerName, g.IsShared, g.CreatedUtc,
       (SELECT COUNT(*) FROM dbo.AppBroadcastGroupMember AS m WHERE m.GroupID = g.GroupID) AS Members
FROM dbo.AppBroadcastGroup AS g LEFT JOIN dbo.AppEmployee AS o ON o.EmployeeID = g.OwnerEmployeeID
WHERE g.IsActive = 1 AND (g.OwnerEmployeeID IS NULL OR g.OwnerEmployeeID = @me OR g.IsShared = 1 OR @admin = 1)
ORDER BY g.GroupName", new { me = caller.EmployeeId, admin = caller.Has(Permissions.BroadcastAdmin) }, cancellationToken: ct))).ToList();
    }

    public async Task<IReadOnlyList<SelectItem>> MembersAsync(int groupId, CancellationToken ct)
    {
        await EnsureGroupVisibleAsync(groupId, false, ct);
        using var cn = await db.OpenAsync(ct);
        return (await cn.QueryAsync<(int Id, string Code, string Name, bool Active)>(new CommandDefinition(@"
SELECT e.EmployeeID, e.EmployeeCode, e.FullName, e.IsActive FROM dbo.AppBroadcastGroupMember AS m JOIN dbo.AppEmployee AS e ON e.EmployeeID = m.EmployeeID
WHERE m.GroupID = @groupId ORDER BY e.FullName", new { groupId }, cancellationToken: ct)))
            .Select(e => new SelectItem(e.Id.ToString(CultureInfo.InvariantCulture), $"{e.Name} ({e.Code}){(e.Active ? "" : " — inactive")}")).ToList();
    }

    /// <summary>Creates or updates a group. Organisation-wide groups (no owner) only with broadcast.admin; others are owned by the caller.</summary>
    public async Task<int> SaveGroupAsync(int? groupId, string name, string? description, bool shared, bool organisation, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        name = (name ?? "").Trim();
        if (name.Length is < 2 or > 100) throw new ReviewException("Group name: 2–100 characters.");
        if (organisation && !caller.Has(Permissions.BroadcastAdmin)) throw new ReviewException("Only broadcast.admin can create organisation-wide groups.");
        try
        {
            return await db.InTransactionAsync(async (cn, tx) =>
            {
                if (groupId is null)
                {
                    var id = await cn.ExecuteScalarAsync<int>(new CommandDefinition(@"
INSERT dbo.AppBroadcastGroup (GroupName, Description, OwnerEmployeeID, IsShared) VALUES (@name, @description, @owner, @shared); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                        new { name, description = string.IsNullOrWhiteSpace(description) ? null : description.Trim(), owner = organisation ? (int?)null : caller.EmployeeId, shared }, tx, cancellationToken: ct));
                    await audit.WriteAsync(cn, tx, "BroadcastGroupCreated", "AppBroadcastGroup", id, null, new { name, shared, organisation }, ct);
                    return id;
                }
                await EnsureGroupEditableAsync(cn, tx, groupId.Value, caller, ct);
                await cn.ExecuteAsync(new CommandDefinition(
                    "UPDATE dbo.AppBroadcastGroup SET GroupName = @name, Description = @description, IsShared = @shared, UpdatedUtc = SYSUTCDATETIME() WHERE GroupID = @groupId",
                    new { name, description = string.IsNullOrWhiteSpace(description) ? null : description.Trim(), shared, groupId }, tx, cancellationToken: ct));
                await audit.WriteAsync(cn, tx, "BroadcastGroupUpdated", "AppBroadcastGroup", groupId, null, new { name, shared }, ct);
                return groupId.Value;
            }, ct);
        }
        catch (Exception ex) when (Orient.Infrastructure.Core.SqlErrorClassifier.IsUniqueViolation(ex)) { throw new ReviewException("A group with this name already exists."); }
    }

    /// <summary>Adds members; every member must be addressable by the caller (BroadcastTargeting.AllowedSetAsync), so a saved group never
    /// widens what the caller may reach.</summary>
    public async Task<int> AddMembersAsync(int groupId, IReadOnlyCollection<int> employeeIds, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        if (employeeIds.Count == 0) throw new ReviewException("Select at least one employee.");
        return await db.InTransactionAsync(async (cn, tx) =>
        {
            await EnsureGroupEditableAsync(cn, tx, groupId, caller, ct);
            var allowed = await BroadcastTargeting.AllowedSetAsync(cn, tx, caller.EmployeeId, caller.Permissions, ct);
            if (allowed is not null && employeeIds.Any(e => !allowed.Contains(e))) throw new ReviewException("One or more employees are outside the employees you may send broadcasts to.");
            var n = 0;
            foreach (var e in employeeIds.Distinct())
                n += Math.Max(0, await cn.ExecuteAsync(new CommandDefinition(@"
IF NOT EXISTS (SELECT 1 FROM dbo.AppBroadcastGroupMember WHERE GroupID = @groupId AND EmployeeID = @e)
   AND EXISTS (SELECT 1 FROM dbo.AppEmployee WHERE EmployeeID = @e AND IsActive = 1)
    INSERT dbo.AppBroadcastGroupMember (GroupID, EmployeeID, AddedByEmployeeID) VALUES (@groupId, @e, @me);", new { groupId, e, me = caller.EmployeeId }, tx, cancellationToken: ct)));
            await audit.WriteAsync(cn, tx, "BroadcastGroupMembersAdded", "AppBroadcastGroup", groupId, null, new { EmployeeIds = employeeIds }, ct);
            return n;
        }, ct);
    }

    public async Task RemoveMemberAsync(int groupId, int employeeId, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        await db.InTransactionAsync(async (cn, tx) =>
        {
            await EnsureGroupEditableAsync(cn, tx, groupId, caller, ct);
            await cn.ExecuteAsync(new CommandDefinition("DELETE FROM dbo.AppBroadcastGroupMember WHERE GroupID = @groupId AND EmployeeID = @employeeId",
                new { groupId, employeeId }, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "BroadcastGroupMemberRemoved", "AppBroadcastGroup", groupId, new { EmployeeID = employeeId }, null, ct);
        }, ct);
    }

    public async Task DeactivateGroupAsync(int groupId, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        await db.InTransactionAsync(async (cn, tx) =>
        {
            await EnsureGroupEditableAsync(cn, tx, groupId, caller, ct);
            await cn.ExecuteAsync(new CommandDefinition("UPDATE dbo.AppBroadcastGroup SET IsActive = 0, UpdatedUtc = SYSUTCDATETIME() WHERE GroupID = @groupId",
                new { groupId }, tx, cancellationToken: ct));
            await audit.WriteAsync(cn, tx, "BroadcastGroupDeactivated", "AppBroadcastGroup", groupId, new { IsActive = true }, new { IsActive = false }, ct);
        }, ct);
    }

    private async Task EnsureGroupVisibleAsync(int groupId, bool edit, CancellationToken ct)
    {
        var caller = await actor.GetAsync(ct);
        using var cn = await db.OpenAsync(ct);
        var g = await cn.QuerySingleOrDefaultAsync<(int? Owner, bool Shared, bool Active)>(new CommandDefinition(
            "SELECT OwnerEmployeeID, IsShared, IsActive FROM dbo.AppBroadcastGroup WHERE GroupID = @groupId", new { groupId }, cancellationToken: ct));
        if (g == default || !g.Active || (!caller.Has(Permissions.BroadcastAdmin) && g.Owner is not null && g.Owner != caller.EmployeeId && !(g.Shared && !edit)))
            throw new ReviewException("Group not found.");
    }

    private static async Task EnsureGroupEditableAsync(System.Data.IDbConnection cn, System.Data.IDbTransaction tx, int groupId, CallerContext caller, CancellationToken ct)
    {
        var g = await cn.QuerySingleOrDefaultAsync<(int? Owner, bool Active)>(new CommandDefinition(
            "SELECT OwnerEmployeeID, IsActive FROM dbo.AppBroadcastGroup WITH (UPDLOCK) WHERE GroupID = @groupId", new { groupId }, tx, cancellationToken: ct));
        var admin = caller.Has(Permissions.BroadcastAdmin);
        if (g == default || !g.Active || (!admin && g.Owner != caller.EmployeeId)) throw new ReviewException("Group not found or not editable by you (organisation groups need broadcast.admin).");
    }
}
