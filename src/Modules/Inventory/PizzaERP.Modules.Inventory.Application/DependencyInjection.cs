namespace PizzaERP.Modules.Inventory.Application;

public static class DependencyInjection
{
    public static Microsoft.Extensions.DependencyInjection.IServiceCollection AddInventoryModule(
        this Microsoft.Extensions.DependencyInjection.IServiceCollection services) => services;
}
