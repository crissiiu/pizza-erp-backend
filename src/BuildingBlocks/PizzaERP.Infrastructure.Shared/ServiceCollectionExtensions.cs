using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;

namespace PizzaERP.Infrastructure.Shared;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPizzaErpSqlServer(this IServiceCollection services)
    {
        services.AddScoped<TenantContext>();
        services.AddScoped<ISqlConnectionFactory, SqlServerConnectionFactory>();
        return services;
    }

}
