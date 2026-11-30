using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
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
        services.AddSingleton<IFuelWorkflowProvider, Services.FuelWorkflowProvider>();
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

        // Server OCR: a primary endpoint (e.g. the office Ollama) plus an optional fallback (e.g. a small local standby
        // model, "Ollama:Fallback"). The composite tries the primary and fails over to the fallback when it is down
        // (or, with FallbackOnLowConfidence, on a low-confidence read). Server OCR is advisory, so both being unreachable
        // only defers the second opinion.
        var primaryOllama = configuration.GetSection(OllamaOptions.Section).Get<OllamaOptions>() ?? new OllamaOptions();
        var fallbackOllama = HasFallback(primaryOllama.Fallback) ? primaryOllama.Fallback : null;
        services.AddHttpClient(OllamaClientNames.Primary, (_, http) => ConfigureOllamaClient(http, primaryOllama));
        if (fallbackOllama is not null)
            services.AddHttpClient(OllamaClientNames.Fallback, (_, http) => ConfigureOllamaClient(http, fallbackOllama));
        services.AddSingleton<Ai.IVisionOcrClient>(sp =>
        {
            var httpFactory = sp.GetRequiredService<IHttpClientFactory>();
            var primary = new Ai.OllamaVisionClient(httpFactory.CreateClient(OllamaClientNames.Primary),
                Options.Create(primaryOllama), sp.GetRequiredService<ILogger<Ai.OllamaVisionClient>>());
            var fallback = fallbackOllama is null ? null : new Ai.OllamaVisionClient(httpFactory.CreateClient(OllamaClientNames.Fallback),
                Options.Create(fallbackOllama), sp.GetRequiredService<ILogger<Ai.OllamaVisionClient>>());
            return new Ai.CompositeVisionOcrClient(primary, fallback, primaryOllama, sp.GetRequiredService<ILogger<Ai.CompositeVisionOcrClient>>());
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

    private static class OllamaClientNames
    {
        public const string Primary = "ollama-primary";
        public const string Fallback = "ollama-fallback";
    }

    private static bool HasFallback(OllamaOptions? f) => f is { Enabled: true } && !string.IsNullOrWhiteSpace(f.BaseUrl);

    private static void ConfigureOllamaClient(System.Net.Http.HttpClient http, OllamaOptions o)
    {
        http.Timeout = TimeSpan.FromSeconds(Math.Max(10, o.TimeoutSeconds));
        if (!string.IsNullOrWhiteSpace(o.ApiKey))
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", o.ApiKey);
    }
}
