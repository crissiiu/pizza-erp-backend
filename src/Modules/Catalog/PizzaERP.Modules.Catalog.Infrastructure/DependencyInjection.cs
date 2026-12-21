using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PizzaERP.Modules.Catalog.Application;
using PizzaERP.Modules.Catalog.Application.Products;

namespace PizzaERP.Modules.Catalog.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddCatalogModule(this IServiceCollection services, IConfiguration configuration)
    {
        _ = configuration;
        services.AddScoped<ICatalogQueryService, CatalogQueryService>();
        services.AddScoped<IProductReadRepository, ProductReadRepository>();
        services.AddScoped<ICatalogManagementRepository, CatalogManagementRepository>();
        return services;
    }
}
