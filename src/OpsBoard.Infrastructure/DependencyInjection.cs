using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpsBoard.Application.Identity;
using OpsBoard.Application.Incidents;
using OpsBoard.Application.Lookups;
using OpsBoard.Application.Realtime;
using OpsBoard.Application.Services;
using OpsBoard.Infrastructure.Assistant;
using OpsBoard.Infrastructure.Identity;
using OpsBoard.Infrastructure.Incidents;
using OpsBoard.Infrastructure.Lookups;
using OpsBoard.Infrastructure.Persistence;
using OpsBoard.Infrastructure.Persistence.Seed;
using OpsBoard.Infrastructure.Services;

namespace OpsBoard.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("OpsBoard")
            ?? throw new InvalidOperationException("ConnectionStrings:OpsBoard is required.");

        services.AddDbContext<OpsBoardDbContext>(options =>
            options.UseNpgsql(connectionString));

        services.AddSingleton(TimeProvider.System);
        services.AddScoped<IIncidentRealtimePublisher, NullIncidentRealtimePublisher>();
        services.AddScoped<StoredUsers>();
        services.AddScoped<ICurrentUser, DemoCurrentUser>();
        services.AddScoped<ILookupData, LookupData>();
        services.AddScoped<IServiceData, ServiceData>();
        services.AddScoped<IIncidentData, IncidentData>();
        services.AddScoped<IIncidentReadData, IncidentReadData>();
        services.AddScoped<IRelatedIncidentData, RelatedIncidentData>();
        services.AddScoped<IPostmortemData, PostmortemData>();
        services.AddScoped<LookupService>();
        services.AddScoped<ServiceService>();
        services.AddScoped<IncidentService>();
        services.AddScoped<IncidentResponseService>();
        services.AddScoped<RelatedIncidentService>();
        services.AddScoped<DemoSeedRunner>();
        services.AddAssistant(configuration);

        return services;
    }
}
