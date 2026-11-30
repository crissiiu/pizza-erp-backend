namespace PizzaERP.Modules.Sales.Application;

public static class DependencyInjection
{
    public static Microsoft.Extensions.DependencyInjection.IServiceCollection AddSalesModule(
        this Microsoft.Extensions.DependencyInjection.IServiceCollection services) => services;
}
