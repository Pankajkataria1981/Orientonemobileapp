using Microsoft.Extensions.Options;
using Orient.Application.Abstractions;
using Orient.Infrastructure.Data;
using Orient.Infrastructure.Operations;
using Orient.Infrastructure.Verification;

namespace Orient.Workers;

/// <summary>Enable/disable individual jobs (section "Workers:Jobs"), e.g. run retention on one server only.</summary>
public sealed class JobToggles
{
    public const string Section = "Workers:Jobs";
    public bool Verification { get; set; } = true;
    public bool Monitoring { get; set; } = true;
    public bool Retention { get; set; } = true;
    public bool Notification { get; set; } = true;
    public bool Broadcast { get; set; } = true;
}

/// <summary>
/// Periodic job base: runs RunOnceAsync every Interval. Database/Ollama outages never stop the service: failures back off
/// exponentially (interval x 2^n, capped at 15 min) and the job resumes automatically when the dependency is back.
/// </summary>
public abstract class PeriodicJob(ILogger logger) : BackgroundService
{
    protected abstract string Name { get; }
    protected abstract bool Enabled { get; }
    protected abstract TimeSpan Interval { get; }
    protected abstract Task RunOnceAsync(CancellationToken ct);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled) { logger.LogInformation("{Job} job disabled by configuration", Name); return; }
        logger.LogInformation("{Job} job started (interval {Interval})", Name, Interval);
        try { await Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(1, 10)), stoppingToken); } // de-synchronise instances
        catch (OperationCanceledException) { return; }
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = Interval;
            try
            {
                await RunOnceAsync(stoppingToken);
                if (failures > 0) logger.LogInformation("{Job} recovered after {Failures} failure(s)", Name, failures);
                failures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                failures++;
                delay = TimeSpan.FromTicks(Math.Min(MaxBackoff.Ticks, Interval.Ticks * (1L << Math.Min(failures, 10))));
                if (DbAvailability.IsUnavailable(ex)) logger.LogWarning("{Job}: database unavailable ({Message}); retry in {Delay}", Name, ex.Message, delay);
                else logger.LogError(ex, "{Job} run failed; retry in {Delay}", Name, delay);
            }
            try { await Task.Delay(delay, stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }
}

public sealed class VerificationJob(VerificationProcessor processor, IOptions<VerificationOptions> o, IOptions<JobToggles> t, ILogger<VerificationJob> logger) : PeriodicJob(logger)
{
    protected override string Name => "Verification";
    protected override bool Enabled => t.Value.Verification;
    protected override TimeSpan Interval => TimeSpan.FromSeconds(Math.Max(5, o.Value.IntervalSeconds));

    protected override async Task RunOnceAsync(CancellationToken ct)
    {
        // Drain the queue while full batches come back, then wait for the next interval.
        while (await processor.RunOnceAsync(ct) >= o.Value.BatchSize && !ct.IsCancellationRequested) { }
    }
}

public sealed class MonitoringJob(MonitoringService service, IOptions<MonitoringOptions> o, IOptions<JobToggles> t, ILogger<MonitoringJob> logger) : PeriodicJob(logger)
{
    protected override string Name => "Monitoring";
    protected override bool Enabled => t.Value.Monitoring;
    protected override TimeSpan Interval => TimeSpan.FromSeconds(Math.Max(30, o.Value.IntervalSeconds));
    protected override Task RunOnceAsync(CancellationToken ct) => service.RunOnceAsync(ct);
}

/// <summary>Nightly retention: runs once per local day inside [RunAtLocal, RunAtLocal + RunWindowHours].</summary>
public sealed class RetentionJob(RetentionService service, IClock clock, IOptions<RetentionOptions> o, IOptions<JobToggles> t, ILogger<RetentionJob> logger) : PeriodicJob(logger)
{
    private DateTime? _lastRunDate;
    protected override string Name => "Retention";
    protected override bool Enabled => t.Value.Retention;
    protected override TimeSpan Interval => TimeSpan.FromSeconds(Math.Max(60, o.Value.CheckIntervalSeconds));

    protected override async Task RunOnceAsync(CancellationToken ct)
    {
        var local = clock.ToLocal(clock.UtcNow);
        var start = BusinessTime.ParseTime(o.Value.RunAtLocal, new TimeSpan(2, 0, 0));
        // Only inside the nightly window, so a service restart during office hours never starts heavy archival.
        if (_lastRunDate == local.Date || local.TimeOfDay < start || local.TimeOfDay > start + TimeSpan.FromHours(Math.Max(1, o.Value.RunWindowHours))) return;
        logger.LogInformation("Nightly retention starting");
        await service.RunAsync(ct);
        _lastRunDate = local.Date;
    }
}

public sealed class NotificationJob(NotificationService service, IOptions<NotificationOptions> o, IOptions<JobToggles> t, ILogger<NotificationJob> logger) : PeriodicJob(logger)
{
    protected override string Name => "Notification";
    protected override bool Enabled => t.Value.Notification;
    protected override TimeSpan Interval => TimeSpan.FromSeconds(Math.Max(10, o.Value.IntervalSeconds));
    protected override Task RunOnceAsync(CancellationToken ct) => service.RunOnceAsync(ct);
}

/// <summary>Broadcasts: send due scheduled broadcasts, push with retry/back-off, expire (BroadcastDispatchService).</summary>
public sealed class BroadcastJob(BroadcastDispatchService service, IOptions<BroadcastOptions> o, IOptions<JobToggles> t, ILogger<BroadcastJob> logger) : PeriodicJob(logger)
{
    protected override string Name => "Broadcast";
    protected override bool Enabled => t.Value.Broadcast;
    protected override TimeSpan Interval => TimeSpan.FromSeconds(Math.Max(10, o.Value.IntervalSeconds));
    protected override Task RunOnceAsync(CancellationToken ct) => service.RunOnceAsync(ct);
}