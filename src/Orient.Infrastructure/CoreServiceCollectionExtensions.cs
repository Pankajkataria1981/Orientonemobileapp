using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orient.Application.Abstractions;
using Orient.Infrastructure.Access;
using Orient.Infrastructure.Audit;
using Orient.Infrastructure.Core;
using Orient.Infrastructure.Push;
using Orient.Infrastructure.SalarySlips;

namespace Orient.Infrastructure;

public static class CoreServiceCollectionExtensions
{
    /// <summary>Registers primitives shared by API, Admin and Workers. Module services register in their own extension methods.</summary>
    public static IServiceCollection AddOrientCore(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<DatabaseOptions>(configuration.GetSection(DatabaseOptions.Section));
        services.Configure<EvidenceStorageOptions>(configuration.GetSection(EvidenceStorageOptions.Section));
        services.Configure<OllamaOptions>(configuration.GetSection(OllamaOptions.Section));
        services.Configure<JwtOptions>(configuration.GetSection(JwtOptions.Section));
        services.Configure<AccessOptions>(configuration.GetSection(AccessOptions.Section));
        services.Configure<PushOptions>(configuration.GetSection(PushOptions.Section));
        services.Configure<SalarySlipStorageOptions>(configuration.GetSection(SalarySlipStorageOptions.Section));

        services.AddMemoryCache();
        services.AddSingleton<IDbConnectionFactory, SqlConnectionFactory>();
        services.AddSingleton<IClock>(_ => new SystemClock(configuration["Organisation:TimeZoneId"]));
        services.AddSingleton<IPasswordHasher, Argon2PasswordHasher>();
        services.AddSingleton<IEvidenceStorage, FileEvidenceStorage>();
        services.AddSingleton<ISettingsProvider, SqlSettingsProvider>();
        services.AddScoped<IAuditWriter, SqlAuditWriter>();

        // Enterprise primitives (design §1.4, §2, §6) — shared by API, portal and Workers.
        services.AddSingleton<IPermissionResolver, SqlPermissionResolver>();
        services.AddSingleton<ActorFactory>();
        services.AddSingleton<IAuditEventWriter, SqlAuditEventWriter>();
        services.AddSingleton<SalarySlipFileStore>();
        services.AddHttpClient<FcmPushSender>((sp, http) =>
            http.Timeout = TimeSpan.FromSeconds(Math.Clamp(sp.GetRequiredService<IOptions<PushOptions>>().Value.Fcm.TimeoutSeconds, 5, 120)));
        services.AddSingleton<IPushSender>(sp =>
        {
            var o = sp.GetRequiredService<IOptions<PushOptions>>().Value.Fcm;
            // NoPushSender unless both the service-account file and the project id are configured (credentials never in config files).
            return o.IsConfigured && File.Exists(o.ServiceAccountPath) ? sp.GetRequiredService<FcmPushSender>() : new NoPushSender();
        });
        services.AddSingleton<PushNotifier>();

        services.AddHttpClient<Ai.IVisionOcrClient, Ai.OllamaVisionClient>((sp, http) =>
        {
            var o = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<OllamaOptions>>().Value;
            http.Timeout = TimeSpan.FromSeconds(Math.Max(10, o.TimeoutSeconds));
            if (!string.IsNullOrWhiteSpace(o.ApiKey))
                http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", o.ApiKey);
        });
        return services;
    }

    /// <summary>
    /// Enterprise module services (access control, leave, salary slips + import, broadcasts, device security). Used by the API;
    /// the portal may call it too (all services take a CallerContext actor — see <see cref="ActorFactory"/>).
    /// </summary>
    public static IServiceCollection AddOrientEnterpriseServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<Services.ApiBehaviorOptions>>(
            new ConfigureFromConfigurationOptions<Services.ApiBehaviorOptions>(configuration.GetSection(Services.ApiBehaviorOptions.Section))));
        services.TryAddSingleton<Security.IAntivirusScanner, Security.DefenderAntivirusScanner>();
        services.TryAddScoped<AccessControlService>();
        services.TryAddScoped<Leave.LeaveService>();
        services.TryAddScoped<SalarySlipService>();
        services.TryAddScoped<SalarySlipImportService>();
        services.TryAddScoped<Broadcasts.BroadcastService>();
        services.TryAddScoped<DeviceSecurity.DeviceSecurityService>();
        return services;
    }
}
