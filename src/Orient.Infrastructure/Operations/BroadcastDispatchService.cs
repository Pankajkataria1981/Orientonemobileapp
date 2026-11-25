using System.Data;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orient.Application.Abstractions;
using Orient.Contracts;
using Orient.Domain;
using Orient.Infrastructure.Access;
using Orient.Infrastructure.Audit;
using Orient.Infrastructure.Broadcasts;
using Orient.Infrastructure.Data;
using Orient.Infrastructure.Push;

namespace Orient.Infrastructure.Operations;

public sealed class BroadcastOptions
{
    public const string Section = "Workers:Broadcast";
    public int IntervalSeconds { get; set; } = 30;
    public int BatchSize { get; set; } = 200;
    /// <summary>A broadcast left in "Sending" longer than this (crashed worker) is processed again (recipient insert is idempotent).</summary>
    public int SendingLeaseMinutes { get; set; } = 10;
}

/// <summary>
/// BroadcastJob logic (design §6): sends due scheduled broadcasts (recipients re-resolved at send time with the sender's CURRENT
/// permissions; a target that is now outside the sender's scope cancels the broadcast and informs the sender — never silently
/// narrowed), pushes data messages (title/body as in the inbox) with exponential back-off up to BroadcastMaxRetries, and expires
/// broadcasts. Provider acceptance is recorded as AcceptedByProvider — never as delivered or read. Multi-instance safe (READPAST claims).
/// </summary>
public sealed class BroadcastDispatchService(IDbConnectionFactory factory, ISettingsProvider settings, IClock clock, IPushSender push, IAuditEventWriter audit,
    IOptions<BroadcastOptions> options, ILogger<BroadcastDispatchService> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly BroadcastOptions _o = options.Value;

    public async Task RunOnceAsync(CancellationToken ct)
    {
        foreach (var (name, step) in new (string, Func<CancellationToken, Task<int>>)[] { ("send due", SendDueAsync), ("push", PushAsync), ("expire", ExpireAsync) })
        {
            try
            {
                var n = await step(ct);
                if (n > 0) logger.LogInformation("Broadcast {Step}: {Count}", name, n);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !DbAvailability.IsUnavailable(ex))
            {
                logger.LogError(ex, "Broadcast step {Step} failed", name);
            }
        }
    }

    private sealed class DueRow
    {
        public Guid BroadcastID { get; set; }
        public int SenderEmployeeID { get; set; }
        public string Title { get; set; } = "";
        public string TargetJson { get; set; } = "[]";
    }

    public async Task<int> SendDueAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        List<DueRow> due;
        using (var cn = await factory.OpenAsync(ct))
            due = (await cn.QueryAsync<DueRow>(new CommandDefinition("""
                -- ScheduledUtc becomes the dispatch time and doubles as the claim lease (the requested time stays in the audit trail)
                UPDATE TOP (50) b SET Status = 2, ScheduledUtc = @now
                OUTPUT inserted.BroadcastID, inserted.SenderEmployeeID, inserted.Title, inserted.TargetJson
                FROM dbo.AppBroadcastMaster AS b WITH (READPAST, ROWLOCK)
                WHERE b.DeletedUtc IS NULL AND ((b.Status = 1 AND b.ScheduledUtc <= @now)
                      OR (b.Status = 2 AND b.SentUtc IS NULL AND b.ScheduledUtc <= @stale))
                  AND (b.ExpiresUtc IS NULL OR b.ExpiresUtc > @now)
                """, new { now, stale = now.AddMinutes(-Math.Max(1, _o.SendingLeaseMinutes)) }, cancellationToken: ct))).ToList();
        foreach (var b in due)
        {
            await Db.InTransactionAsync(factory, async (cn, tx) =>
            {
                var access = await SqlPermissionResolver.LoadAsync(cn, b.SenderEmployeeID, ct, tx);
                List<BroadcastTargetDto> targets;
                try { targets = JsonSerializer.Deserialize<List<BroadcastTargetDto>>(b.TargetJson, Json) ?? new(); }
                catch (JsonException) { targets = new(); }
                var res = await BroadcastTargeting.ResolveAsync(cn, tx, b.SenderEmployeeID, access.Permissions, targets, ct);
                var system = new Application.Common.CallerContext { EmployeeId = b.SenderEmployeeID, DeviceId = Guid.Empty };
                if (!access.IsActive || res.OutsideScope.Count > 0 || res.Invalid.Count > 0 || res.Recipients.Count == 0)
                {
                    var reason = !access.IsActive ? "the sender is no longer active"
                        : res.OutsideScope.Count > 0 ? "a target is now outside the sender's permitted recipients"
                        : res.Recipients.Count == 0 ? "the targets no longer contain any active employee" : "the targets are no longer valid";
                    await cn.ExecuteAsync(new CommandDefinition("UPDATE dbo.AppBroadcastMaster SET Status = 4, CancelledUtc = @now WHERE BroadcastID = @id",
                        new { now, id = b.BroadcastID }, tx, cancellationToken: ct));
                    await OpsWriter.NotifyAsync(cn, tx, b.SenderEmployeeID, "Scheduled broadcast cancelled", $"\"{Db.Truncate(b.Title, 120)}\" was not sent: {reason}.", "Broadcast", ct: ct);
                    await audit.WriteAsync(AuditEventEntry.For(system, AuditModules.Broadcast, "ScheduledBroadcastCancelled", "Broadcast", b.BroadcastID.ToString(),
                        result: AuditEventResult.Failure, severity: AuditEventSeverity.Warning) with { Metadata = new { reason } }, cn, tx, ct);
                    return 0;
                }
                await BroadcastService.InsertRecipientsAsync(cn, tx, b.BroadcastID, res.Recipients, push.Enabled, now, ct);
                await cn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.AppBroadcastMaster SET Status = 3, SentUtc = @now, ResolvedRecipientCount = @count WHERE BroadcastID = @id AND Status = 2
                    """, new { now, count = res.Recipients.Count, id = b.BroadcastID }, tx, cancellationToken: ct));
                await audit.WriteAsync(AuditEventEntry.For(system, AuditModules.Broadcast, "ScheduledBroadcastSent", "Broadcast", b.BroadcastID.ToString()) with
                { NewValue = new { recipients = res.Recipients.Count } }, cn, tx, ct);
                return 0;
            }, ct);
        }
        return due.Count;
    }

    private sealed class PushRow
    {
        public long DeliveryID { get; set; }
        public Guid BroadcastID { get; set; }
        public int EmployeeID { get; set; }
        public int RetryCount { get; set; }
        public string? PushToken { get; set; }
        public string Title { get; set; } = "";
        public string Body { get; set; } = "";
        public byte Priority { get; set; }
        public string CategoryCode { get; set; } = "";
        public bool RequireAck { get; set; }
        public bool Delivered { get; set; }
    }

    public async Task<int> PushAsync(CancellationToken ct)
    {
        if (!push.Enabled) return 0;
        var now = clock.UtcNow;
        var maxRetries = Math.Clamp(await settings.GetIntAsync(SettingKeys.BroadcastMaxRetries, 5, null, ct), 0, 20);
        using var cn = await factory.OpenAsync(ct);
        var rows = (await cn.QueryAsync<PushRow>(new CommandDefinition("""
            UPDATE TOP (@n) d SET NextAttemptUtc = DATEADD(MINUTE, 5, @now)
            OUTPUT inserted.DeliveryID, inserted.BroadcastID, inserted.EmployeeID, inserted.RetryCount,
                   dev.PushToken, b.Title, b.Body, b.Priority, c.Code AS CategoryCode, b.RequireAck,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.AppBroadcastDelivery AS x WHERE x.BroadcastID = d.BroadcastID AND x.EmployeeID = d.EmployeeID AND x.Status = 4)
                             THEN 1 ELSE 0 END AS BIT) AS Delivered
            FROM dbo.AppBroadcastDelivery AS d WITH (READPAST, ROWLOCK)
            JOIN dbo.AppBroadcastMaster AS b ON b.BroadcastID = d.BroadcastID
            JOIN dbo.AppBroadcastCategory AS c ON c.CategoryID = b.CategoryID
            LEFT JOIN dbo.AppDeviceRegistration AS dev ON dev.DeviceID = d.DeviceID AND dev.Status = 1
            WHERE d.Channel = 'push' AND d.Status IN (1, 3) AND d.NextAttemptUtc IS NOT NULL AND d.NextAttemptUtc <= @now
              AND b.Status = 3 AND b.DeletedUtc IS NULL AND (b.ExpiresUtc IS NULL OR b.ExpiresUtc > @now)
            """, new { n = Math.Clamp(_o.BatchSize, 1, 1000), now }, cancellationToken: ct))).ToList();
        foreach (var r in rows)
        {
            if (r.Delivered || string.IsNullOrWhiteSpace(r.PushToken))
            {
                await cn.ExecuteAsync(new CommandDefinition("UPDATE dbo.AppBroadcastDelivery SET NextAttemptUtc = NULL, ProviderResponse = @why WHERE DeliveryID = @id",
                    new { id = r.DeliveryID, why = r.Delivered ? "skipped: already fetched by the app" : "skipped: no push token / device not approved" }, cancellationToken: ct));
                continue;
            }
            var priority = (BroadcastPriority)r.Priority;
            var message = new PushMessage(r.Title, r.Body.Length > 240 ? r.Body[..240] + "…" : r.Body, NotificationChannels.For(priority),
                new Dictionary<string, string>
                {
                    ["type"] = "broadcast", ["broadcastId"] = r.BroadcastID.ToString(), ["priority"] = ((int)priority).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["category"] = r.CategoryCode, ["requireAck"] = r.RequireAck ? "1" : "0"
                }, HighPriority: priority != BroadcastPriority.Normal);
            var result = await push.SendAsync(r.PushToken, message, ct);
            if (result.Accepted)
                await cn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.AppBroadcastDelivery SET Status = 2, AttemptUtc = SYSUTCDATETIME(), NextAttemptUtc = NULL, ProviderResponse = @resp, Attempt = RetryCount + 1
                    WHERE DeliveryID = @id
                    """, new { id = r.DeliveryID, resp = Db.Truncate(result.ProviderResponse, 500) }, cancellationToken: ct));
            else
            {
                var retry = r.RetryCount + 1;
                var giveUp = result.PermanentFailure || retry > maxRetries;
                await cn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.AppBroadcastDelivery SET Status = 3, AttemptUtc = SYSUTCDATETIME(), RetryCount = @retry, Attempt = @retry + 1, ProviderResponse = @resp,
                           NextAttemptUtc = CASE WHEN @giveUp = 1 THEN NULL ELSE DATEADD(MINUTE, @delay, SYSUTCDATETIME()) END
                    WHERE DeliveryID = @id
                    """, new { id = r.DeliveryID, retry, giveUp, delay = (int)Math.Min(60, Math.Pow(2, retry)), resp = Db.Truncate(result.ProviderResponse, 500) },
                    cancellationToken: ct));
            }
        }
        return rows.Count;
    }

    public async Task<int> ExpireAsync(CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        return await cn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.AppBroadcastMaster SET Status = 5 WHERE Status IN (1, 3) AND ExpiresUtc IS NOT NULL AND ExpiresUtc <= SYSUTCDATETIME() AND DeletedUtc IS NULL;
            UPDATE d SET NextAttemptUtc = NULL, ProviderResponse = N'not sent: broadcast expired'
            FROM dbo.AppBroadcastDelivery AS d JOIN dbo.AppBroadcastMaster AS b ON b.BroadcastID = d.BroadcastID
            WHERE b.Status = 5 AND d.Status IN (1, 3) AND d.NextAttemptUtc IS NOT NULL;
            """, cancellationToken: ct));
    }
}
