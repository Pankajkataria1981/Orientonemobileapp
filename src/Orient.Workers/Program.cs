using Orient.Infrastructure;
using Orient.Infrastructure.Logging;
using Orient.Workers;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "OrientWorkers");
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(o => { o.IncludeScopes = true; o.UseUtcTimestamp = true; });
builder.Logging.AddOrientFileLogging(builder.Configuration);
if (OperatingSystem.IsWindows()) builder.Logging.AddEventLog(o => { if (OperatingSystem.IsWindows()) o.SourceName = "OrientWorkers"; });

builder.Services.AddOrientCore(builder.Configuration);
builder.Services.AddOrientWorkerServices(builder.Configuration);
builder.Services.Configure<JobToggles>(builder.Configuration.GetSection(JobToggles.Section));
builder.Services.AddHostedService<VerificationJob>();
builder.Services.AddHostedService<MonitoringJob>();
builder.Services.AddHostedService<RetentionJob>();
builder.Services.AddHostedService<NotificationJob>();
builder.Services.AddHostedService<BroadcastJob>();

builder.Build().Run();
