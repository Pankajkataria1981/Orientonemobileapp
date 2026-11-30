using Orient.Admin.Data;
using Orient.Admin.Services;

namespace Orient.Admin.Infrastructure;

public static class ServiceRegistration
{
    public static IServiceCollection AddPortalRepositories(this IServiceCollection services)
    {
        services.AddScoped<AccountRepository>();
        services.AddScoped<LookupRepository>();
        services.AddScoped<DashboardRepository>();
        services.AddScoped<TrackingRepository>();
        services.AddScoped<ActivityRepository>();
        services.AddScoped<AttendanceRepository>();
        services.AddScoped<VisitRepository>();
        services.AddScoped<VisitPlanningRepository>();
        services.AddScoped<MasterRepository>();
        services.AddScoped<FuelRepository>();
        services.AddScoped<VehicleRepository>();
        services.AddScoped<FuelWorkflowRepository>();
        services.AddScoped<EmployeeRepository>();
        services.AddScoped<OrganisationRepository>();
        services.AddScoped<AlertRepository>();
        services.AddScoped<SyncRepository>();
        services.AddScoped<RoleRepository>();
        services.AddScoped<SettingsRepository>();
        services.AddScoped<AuditRepository>();
        return services;
    }

    public static IServiceCollection AddPortalServices(this IServiceCollection services)
    {
        services.AddSingleton<BrandingService>();
        services.AddScoped<LiveTrackingService>();
        services.AddScoped<RouteService>();
        services.AddScoped<ExportService>();
        services.AddScoped<ReviewService>();
        services.AddScoped<AttendanceService>();
        services.AddScoped<VisitPlanningService>();
        services.AddScoped<MasterService>();
        services.AddScoped<FuelService>();
        services.AddScoped<VehicleService>();
        services.AddScoped<FuelWorkflowService>();
        services.AddScoped<EmployeeService>();
        services.AddScoped<OrganisationService>();
        services.AddScoped<AlertService>();
        services.AddScoped<RoleService>();
        services.AddScoped<SettingsService>();
        services.AddScoped<BrandingAdminService>();
        services.AddScoped<ReportService>();
        // enterprise modules (portal side; business rules live in Orient.Infrastructure)
        services.AddScoped<Controllers.UnitService>();
        services.AddScoped<LeaveAdminService>();
        services.AddScoped<SalarySlipAdminService>();
        services.AddScoped<BroadcastAdminService>();
        services.AddScoped<SecurityDashboardService>();
        return services;
    }
}
