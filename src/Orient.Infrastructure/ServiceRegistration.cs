using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Orient.Infrastructure.Operations;
using Orient.Infrastructure.Security;
using Orient.Infrastructure.Services;
using Orient.Infrastructure.Verification;

namespace Orient.Infrastructure;

public static class ServiceRegistration
{
    /// <summary>Services used by Orient.API (call after AddOrientCore).</summary>
    public static IServiceCollection AddOrientApiServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ApiBehaviorOptions>(configuration.GetSection(ApiBehaviorOptions.Section));
        services.PostConfigure<ApiBehaviorOptions>(o =>
        {
            if (bool.TryParse(configuration["AppUpdate:AllowAnonymousDownload"], out var anon)) o.AllowAnonymousAppDownload = anon;
        });
        services.AddSingleton<ITokenService, TokenService>();
        services.AddSingleton<IAntivirusScanner, DefenderAntivirusScanner>();
        services.AddSingleton<RuleContextLoader>();
        services.AddSingleton<EmployeeDirectory>();
        services.AddScoped<DeviceService>();
        services.AddScoped<AuthService>();
        services.AddScoped<IngestionSupport>();
        services.AddScoped<AttendanceDutyService>();
        services.AddScoped<TrackingService>();
        services.AddScoped<VisitService>();
        services.AddScoped<FuelService>();
        services.AddScoped<EvidenceService>();
        services.AddScoped<ArchiveService>();
        services.AddScoped<SyncService>();
        services.AddScoped<CommonService>();
        services.AddScoped<ReportService>();
        services.AddOrientEnterpriseServices(configuration);
        return services;
    }

    /// <summary>Services used by Orient.Workers (call after AddOrientCore). Also usable from tests.</summary>
    public static IServiceCollection AddOrientWorkerServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<VerificationOptions>(configuration.GetSection(VerificationOptions.Section));
        services.Configure<MonitoringOptions>(configuration.GetSection(MonitoringOptions.Section));
        services.Configure<RetentionOptions>(configuration.GetSection(RetentionOptions.Section));
        services.Configure<NotificationOptions>(configuration.GetSection(NotificationOptions.Section));
        services.Configure<SmtpOptions>(configuration.GetSection(SmtpOptions.Section));
        services.Configure<BroadcastOptions>(configuration.GetSection(BroadcastOptions.Section));
        services.AddSingleton<RuleContextLoader>();
        services.AddSingleton<VerificationProcessor>();
        services.AddSingleton<MonitoringService>();
        services.AddSingleton<RetentionService>();
        services.AddSingleton<IEmailSender, MailKitEmailSender>();
        services.AddSingleton<NotificationService>();
        services.AddSingleton<BroadcastDispatchService>();
        return services;
    }
}
