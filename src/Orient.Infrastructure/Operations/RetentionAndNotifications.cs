using System.Data;
using Dapper;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using Orient.Application.Abstractions;
using Orient.Domain;
using Orient.Infrastructure.Data;

namespace Orient.Infrastructure.Operations;

public sealed class RetentionOptions
{
    public const string Section = "Workers:Retention";
    /// <summary>Local time of day (HH:mm) after which the nightly run starts.</summary>
    public string RunAtLocal { get; set; } = "02:00";
    /// <summary>Length of the nightly window in which the run may start.</summary>
    public int RunWindowHours { get; set; } = 4;
    public int GpsArchiveBatchSize { get; set; } = 5000;
    public int? GpsArchiveMaxBatches { get; set; } = 200;
    public int EvidenceMaxRows { get; set; } = 1000;
    public int TokenPurgeOlderThanDays { get; set; } = 30;
    public int CheckIntervalSeconds { get; set; } = 600;
}

/// <summary>
/// Nightly retention: usp_Retention_ArchiveGps / PurgeGpsArchive / MarkEvidenceForDeletion (+ file delete + ConfirmEvidenceDeleted) /
/// PurgeExpiredTokens / PurgeOperationalLogs. Cut-offs come from the settings (procedures read GPSDataRetentionDays, RouteHistoryRetentionDays,
/// PhotoRetentionDays when @CutoffUtc is NULL and refuse unsafe values). Every run is logged in AppRetentionRun by the procedures.
/// </summary>
public sealed class RetentionService(IDbConnectionFactory factory, IEvidenceStorage storage, IOptions<RetentionOptions> options, ILogger<RetentionService> logger)
{
    private readonly RetentionOptions _o = options.Value;

    public async Task RunAsync(CancellationToken ct)
    {
        await StepAsync("ArchiveGps", cn => cn.QuerySingleAsync(new CommandDefinition("dbo.usp_Retention_ArchiveGps",
            new { CutoffUtc = (DateTime?)null, BatchSize = _o.GpsArchiveBatchSize, MaxBatches = _o.GpsArchiveMaxBatches },
            commandType: CommandType.StoredProcedure, commandTimeout: 3600, cancellationToken: ct)), ct);
        await StepAsync("PurgeGpsArchive", cn => cn.QuerySingleAsync(new CommandDefinition("dbo.usp_Retention_PurgeGpsArchive",
            new { CutoffUtc = (DateTime?)null, BatchSize = 10000, MaxBatches = (int?)null }, commandType: CommandType.StoredProcedure, commandTimeout: 3600, cancellationToken: ct)), ct);
        await EvidenceAsync(ct);
        await EvidenceOffloadAsync(ct);
        await StepAsync("PurgeExpiredTokens", cn => cn.QuerySingleAsync(new CommandDefinition("dbo.usp_Retention_PurgeExpiredTokens",
            new { OlderThanDays = _o.TokenPurgeOlderThanDays, BatchSize = 5000 }, commandType: CommandType.StoredProcedure, commandTimeout: 3600, cancellationToken: ct)), ct);
        await StepAsync("PurgeOperationalLogs", cn => cn.QuerySingleAsync(new CommandDefinition("dbo.usp_Retention_PurgeOperationalLogs",
            new { CutoffUtc = (DateTime?)null, BatchSize = 10000 }, commandType: CommandType.StoredProcedure, commandTimeout: 3600, cancellationToken: ct)), ct);
        // Enterprise modules (0020/0021/0024). These procedures refuse to run inside a transaction: each call is a plain command.
        await StepAsync("ArchiveAuditEvents", cn => cn.QuerySingleAsync(new CommandDefinition("dbo.usp_Retention_ArchiveAuditEvents",
            new { CutoffUtc = (DateTime?)null, BatchSize = 5000, MaxBatches = (int?)_o.GpsArchiveMaxBatches }, commandType: CommandType.StoredProcedure, commandTimeout: 3600, cancellationToken: ct)), ct);
        await StepAsync("ArchiveDeviceEvents", cn => cn.QuerySingleAsync(new CommandDefinition("dbo.usp_Retention_ArchiveDeviceEvents",
            new { CutoffUtc = (DateTime?)null, BatchSize = 5000, MaxBatches = (int?)_o.GpsArchiveMaxBatches }, commandType: CommandType.StoredProcedure, commandTimeout: 3600, cancellationToken: ct)), ct);
        await PurgeBroadcastsAsync(ct);
    }

    /// <summary>usp_Retention_PurgeBroadcasts (BroadcastRetentionDays ≥ 365) and deletion of the attachment files it lists.</summary>
    public async Task<int> PurgeBroadcastsAsync(CancellationToken ct)
    {
        var files = new List<(Guid BroadcastID, string AttachmentPath)>();
        try
        {
            using var cn = await factory.OpenAsync(ct);
            using var grid = await cn.QueryMultipleAsync(new CommandDefinition("dbo.usp_Retention_PurgeBroadcasts", new { CutoffUtc = (DateTime?)null, MaxBroadcasts = 500 },
                commandType: CommandType.StoredProcedure, commandTimeout: 3600, cancellationToken: ct));
            files.AddRange(await grid.ReadAsync<(Guid BroadcastID, string AttachmentPath)>());
            var summary = await grid.ReadSingleAsync();
            logger.LogInformation("Retention PurgeBroadcasts: {Result}", (object)System.Text.Json.JsonSerializer.Serialize((IDictionary<string, object>)summary));
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !DbAvailability.IsUnavailable(ex))
        {
            logger.LogError(ex, "Retention step PurgeBroadcasts failed");
            return 0;
        }
        var deleted = 0;
        foreach (var f in files)
        {
            try { await storage.DeleteAsync(f.AttachmentPath, ct); deleted++; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // The row is gone; the orphan file is logged for manual cleanup (it is outside any web root and unreachable).
                logger.LogError(ex, "Could not delete attachment of purged broadcast {BroadcastId} ({Path})", f.BroadcastID, f.AttachmentPath);
            }
        }
        return deleted;
    }

    private async Task StepAsync(string name, Func<IDbConnection, Task<dynamic>> step, CancellationToken ct)
    {
        try
        {
            using var cn = await factory.OpenAsync(ct);
            var r = await step(cn);
            logger.LogInformation("Retention {Step}: {Result}", name, (object)System.Text.Json.JsonSerializer.Serialize((IDictionary<string, object>)r));
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !DbAvailability.IsUnavailable(ex))
        {
            // Refusals (unsafe cut-off) and failures are recorded in AppRetentionRun by the procedure; continue with the next step.
            logger.LogError(ex, "Retention step {Step} failed", name);
        }
    }

    private sealed class EvidenceToDelete
    {
        public Guid EvidenceID { get; set; }
        public string? StoragePath { get; set; }
    }

    public async Task<int> EvidenceAsync(CancellationToken ct)
    {
        var items = new List<EvidenceToDelete>();
        try
        {
            using var cn = await factory.OpenAsync(ct);
            using (var grid = await cn.QueryMultipleAsync(new CommandDefinition("dbo.usp_Retention_MarkEvidenceForDeletion",
                       new { CutoffUtc = (DateTime?)null, MaxRows = _o.EvidenceMaxRows }, commandType: CommandType.StoredProcedure, commandTimeout: 3600, cancellationToken: ct)))
            {
                items.AddRange(await grid.ReadAsync<EvidenceToDelete>());
            }
            // Rows marked by an earlier run whose file deletion did not finish (crash) are completed too.
            items.AddRange(await cn.QueryAsync<EvidenceToDelete>(new CommandDefinition("""
                SELECT TOP (@n) EvidenceID, StoragePath FROM dbo.AppEvidence
                WHERE RetentionStatus = 1 AND FileDeletedUtc IS NULL AND MarkedForDeletionUtc < DATEADD(HOUR, -1, SYSUTCDATETIME())
                """, new { n = _o.EvidenceMaxRows }, cancellationToken: ct)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !DbAvailability.IsUnavailable(ex))
        {
            logger.LogError(ex, "Retention MarkEvidenceForDeletion failed");
            return 0;
        }

        var deleted = 0;
        foreach (var e in items.DistinctBy(x => x.EvidenceID))
        {
            try
            {
                if (!string.IsNullOrEmpty(e.StoragePath)) await storage.DeleteAsync(e.StoragePath, ct);
                using var cn = await factory.OpenAsync(ct);
                await cn.ExecuteAsync(new CommandDefinition("dbo.usp_Retention_ConfirmEvidenceDeleted", new { EvidenceID = e.EvidenceID },
                    commandType: CommandType.StoredProcedure, cancellationToken: ct));
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogError(ex, "Could not delete evidence file {EvidenceId}; it stays marked and is retried next run", e.EvidenceID);
            }
        }
        if (deleted > 0) logger.LogInformation("Retention: {Count} evidence file(s) deleted", deleted);
        return deleted;
    }

    private sealed class EvidenceToOffload
    {
        public Guid EvidenceID { get; set; }
        public string? StoragePath { get; set; }
    }

    /// <summary>
    /// Option B photo offload: delete from THIS server the evidence files the office archive agent has already
    /// confirmed (usp_Archive_ListForOffload returns nothing unless PhotoOffloadEnabled is on and the row is
    /// office-confirmed + past the offload age). The file leaves the server; the row and the office copy remain,
    /// so the photo is restorable on request.
    /// </summary>
    public async Task<int> EvidenceOffloadAsync(CancellationToken ct)
    {
        var items = new List<EvidenceToOffload>();
        try
        {
            using var cn = await factory.OpenAsync(ct);
            using var grid = await cn.QueryMultipleAsync(new CommandDefinition("dbo.usp_Archive_ListForOffload",
                new { AfterDays = (int?)null, MaxRows = _o.EvidenceMaxRows }, commandType: CommandType.StoredProcedure, commandTimeout: 3600, cancellationToken: ct));
            items.AddRange(await grid.ReadAsync<EvidenceToOffload>());
            await grid.ReadAsync(); // consume the RowsEligible summary row
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !DbAvailability.IsUnavailable(ex))
        {
            logger.LogError(ex, "Retention EvidenceOffload (list) failed");
            return 0;
        }

        var offloaded = 0;
        foreach (var e in items.DistinctBy(x => x.EvidenceID))
        {
            if (string.IsNullOrEmpty(e.StoragePath)) continue;
            try
            {
                await storage.DeleteAsync(e.StoragePath, ct);
                using var cn = await factory.OpenAsync(ct);
                await cn.ExecuteAsync(new CommandDefinition("dbo.usp_Archive_MarkOffloaded", new { e.EvidenceID },
                    commandType: CommandType.StoredProcedure, cancellationToken: ct));
                offloaded++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The file could not be deleted; leave the row ArchivedConfirmed so the next run retries.
                logger.LogError(ex, "Could not offload evidence file {EvidenceId}; it stays on the server and is retried next run", e.EvidenceID);
            }
        }
        if (offloaded > 0) logger.LogInformation("Offload: {Count} evidence file(s) removed from this server (office archive holds the copy)", offloaded);
        return offloaded;
    }
}

public sealed class SmtpOptions
{
    public const string Section = "Smtp";
    /// <summary>Empty = e-mail sending disabled (outbox rows stay pending).</summary>
    public string? Host { get; set; }
    public int Port { get; set; } = 587;
    /// <summary>None | StartTls | SslOnConnect | Auto</summary>
    public string Security { get; set; } = "StartTls";
    public string? UserName { get; set; }
    public string? Password { get; set; }
    public string FromAddress { get; set; } = "";
    public string FromName { get; set; } = "OrientOne";
    public int TimeoutSeconds { get; set; } = 30;
    public bool Enabled => !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(FromAddress);
}

public sealed class NotificationOptions
{
    public const string Section = "Workers:Notification";
    public int IntervalSeconds { get; set; } = 60;
    public int BatchSize { get; set; } = 20;
    public int MaxAttempts { get; set; } = 8;
    public int FollowUpReminderHoursAhead { get; set; } = 24;
    /// <summary>E-mail the employee's manager for new High/Critical alerts.</summary>
    public bool EmailHighAlerts { get; set; } = true;
}

public interface IEmailSender
{
    bool Enabled { get; }
    Task SendAsync(string to, string? cc, string subject, string body, bool isHtml, CancellationToken ct);
}

/// <summary>SMTP via MailKit (MIT; System.Net.Mail.SmtpClient is not recommended for new development by Microsoft).</summary>
public sealed class MailKitEmailSender(IOptions<SmtpOptions> options) : IEmailSender
{
    private readonly SmtpOptions _o = options.Value;
    public bool Enabled => _o.Enabled;

    public async Task SendAsync(string to, string? cc, string subject, string body, bool isHtml, CancellationToken ct)
    {
        var msg = new MimeMessage();
        msg.From.Add(new MailboxAddress(_o.FromName, _o.FromAddress));
        msg.To.AddRange(InternetAddressList.Parse(to.Replace(';', ',')));
        if (!string.IsNullOrWhiteSpace(cc)) msg.Cc.AddRange(InternetAddressList.Parse(cc.Replace(';', ',')));
        msg.Subject = subject;
        msg.Body = new TextPart(isHtml ? "html" : "plain") { Text = body };
        using var client = new SmtpClient { Timeout = _o.TimeoutSeconds * 1000 };
        var security = Enum.TryParse<SecureSocketOptions>(_o.Security, true, out var s) ? s : SecureSocketOptions.StartTls;
        if (string.IsNullOrWhiteSpace(_o.Host)) throw new InvalidOperationException("Smtp:Host is not configured.");
        await client.ConnectAsync(_o.Host, _o.Port, security, ct);
        if (!string.IsNullOrEmpty(_o.UserName)) await client.AuthenticateAsync(_o.UserName, _o.Password ?? "", ct);
        await client.SendAsync(msg, ct);
        await client.DisconnectAsync(true, ct);
    }
}

/// <summary>AppEmailOutbox sender (claim with READPAST; retry with backoff; abandon after MaxAttempts), alert e-mails, follow-up reminders.</summary>
public sealed class NotificationService(IDbConnectionFactory factory, IEmailSender sender, IClock clock, IOptions<NotificationOptions> options,
    ILogger<NotificationService> logger)
{
    private readonly NotificationOptions _o = options.Value;
    private bool _warnedDisabled;

    public async Task RunOnceAsync(CancellationToken ct)
    {
        await FollowUpRemindersAsync(ct);
        if (_o.EmailHighAlerts) await QueueAlertEmailsAsync(ct);
        await SendOutboxAsync(ct);
    }

    private sealed class OutboxRow
    {
        public long EmailID { get; set; }
        public string ToAddress { get; set; } = "";
        public string? CcAddress { get; set; }
        public string Subject { get; set; } = "";
        public string Body { get; set; } = "";
        public bool IsHtml { get; set; }
        public int Attempts { get; set; }
    }

    public async Task<int> SendOutboxAsync(CancellationToken ct)
    {
        if (!sender.Enabled)
        {
            if (!_warnedDisabled) { logger.LogWarning("SMTP is not configured (Smtp:Host/FromAddress); e-mails stay in AppEmailOutbox"); _warnedDisabled = true; }
            return 0;
        }
        using var cn = await factory.OpenAsync(ct);
        var now = clock.UtcNow;
        var batch = (await cn.QueryAsync<OutboxRow>(new CommandDefinition("""
            UPDATE TOP (@n) o SET Status = 1, Attempts = Attempts + 1, NextAttemptUtc = DATEADD(MINUTE, 10, @now)
            OUTPUT inserted.EmailID, inserted.ToAddress, inserted.CcAddress, inserted.Subject, inserted.Body, inserted.IsHtml, inserted.Attempts
            FROM dbo.AppEmailOutbox AS o WITH (READPAST, ROWLOCK)
            WHERE o.Status IN (0, 1, 3) AND o.NextAttemptUtc <= @now
            """, new { n = _o.BatchSize, now }, cancellationToken: ct))).ToList();
        foreach (var m in batch)
        {
            try
            {
                await sender.SendAsync(m.ToAddress, m.CcAddress, m.Subject, m.Body, m.IsHtml, ct);
                await cn.ExecuteAsync(new CommandDefinition("UPDATE dbo.AppEmailOutbox SET Status = 2, SentUtc = SYSUTCDATETIME(), LastError = NULL WHERE EmailID = @id",
                    new { id = m.EmailID }, cancellationToken: ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var abandon = m.Attempts >= _o.MaxAttempts;
                logger.LogWarning(ex, "E-mail {EmailId} failed (attempt {Attempt}){Abandon}", m.EmailID, m.Attempts, abandon ? " – abandoned" : "");
                await cn.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.AppEmailOutbox SET Status = @status, LastError = @error, NextAttemptUtc = DATEADD(MINUTE, @delay, SYSUTCDATETIME()) WHERE EmailID = @id
                    """, new { id = m.EmailID, status = (byte)(abandon ? 4 : 3), error = Db.Truncate(ex.Message, 1000), delay = (int)Math.Min(720, Math.Pow(2, m.Attempts)) },
                    cancellationToken: ct));
            }
        }
        return batch.Count;
    }

    /// <summary>New High/Critical alerts: queue an e-mail to the employee's manager (or department head) and mark the alert as notified.</summary>
    public async Task<int> QueueAlertEmailsAsync(CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        var alerts = (await cn.QueryAsync<(long AlertID, string Title, string? Message, string? Email, string? EmployeeName)>(new CommandDefinition("""
            UPDATE TOP (50) a SET NotifiedUtc = SYSUTCDATETIME()
            OUTPUT inserted.AlertID, inserted.Title, inserted.Message, m.Email, e.FullName
            FROM dbo.AppAlert AS a WITH (READPAST, ROWLOCK)
            LEFT JOIN dbo.AppEmployee AS e ON e.EmployeeID = a.EmployeeID
            LEFT JOIN dbo.AppDepartment AS d ON d.DepartmentID = e.DepartmentID
            LEFT JOIN dbo.AppEmployee AS m ON m.EmployeeID = ISNULL(e.ManagerEmployeeID, d.HeadEmployeeID)
            WHERE a.NotifiedUtc IS NULL AND a.Status = 1 AND a.Severity >= 3
            """, cancellationToken: ct))).ToList();
        foreach (var a in alerts.Where(x => !string.IsNullOrWhiteSpace(x.Email)))
            await cn.ExecuteAsync(new CommandDefinition("""
                INSERT dbo.AppEmailOutbox (ToAddress, Subject, Body, IsHtml, ReferenceType, ReferenceID) VALUES (@to, @subject, @body, 0, 'AppAlert', @id)
                """, new
            {
                to = a.Email, subject = Db.Truncate($"[Orient] {a.Title}" + (a.EmployeeName is null ? "" : $" – {a.EmployeeName}"), 300),
                body = $"{a.Title}\n\n{a.Message}\n\nThis is an automated flag for review, not a finding of misconduct. Open the admin portal to review (alert #{a.AlertID}).",
                id = a.AlertID.ToString(System.Globalization.CultureInfo.InvariantCulture)
            }, cancellationToken: ct));
        return alerts.Count;
    }

    public async Task<int> FollowUpRemindersAsync(CancellationToken ct)
    {
        using var cn = await factory.OpenAsync(ct);
        return await cn.ExecuteAsync(new CommandDefinition("""
            INSERT dbo.AppNotification (EmployeeID, Title, Body, Category, ReferenceType, ReferenceID)
            SELECT f.AssignedToEmployeeID, N'Follow-up due', LEFT(N'Follow-up for ' + v.PartyName + ISNULL(N': ' + f.NextAction, N''), 2000), 'FollowUp', 3, f.VisitID
            FROM dbo.AppVisitFollowUp AS f JOIN dbo.AppVisitMaster AS v ON v.VisitID = f.VisitID
            WHERE f.Status = 1 AND f.FollowUpDateUtc IS NOT NULL AND f.FollowUpDateUtc <= @until
              AND NOT EXISTS (SELECT 1 FROM dbo.AppNotification AS n WHERE n.EmployeeID = f.AssignedToEmployeeID AND n.Category = 'FollowUp' AND n.ReferenceID = f.VisitID)
            """, new { until = clock.UtcNow.AddHours(_o.FollowUpReminderHoursAhead) }, cancellationToken: ct));
    }
}
