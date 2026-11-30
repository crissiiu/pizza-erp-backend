namespace PizzaERP.Modules.Identity.Application;

public static class DependencyInjection
{
    public static Microsoft.Extensions.DependencyInjection.IServiceCollection AddIdentityModule(
        this Microsoft.Extensions.DependencyInjection.IServiceCollection services) => services;
}
