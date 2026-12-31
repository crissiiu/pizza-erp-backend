using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Reporting.Application;
namespace PizzaERP.Reporting.Infrastructure;
public static class ReportingRegistration
{
    public static IServiceCollection AddReportingCore(this IServiceCollection services)
    {
        services.AddSingleton(sp =>
        {
            var c = sp.GetRequiredService<IConfiguration>(); var connection = c.GetConnectionString("Reporting") ?? throw new InvalidOperationException("Configure Reporting DB");
            ReportingStore.RequireDatabase(connection, c["Reporting:ExpectedDatabase"] ?? throw new InvalidOperationException("Set expected Reporting DB")); return new MessageStore(connection);
        });
        services.AddSingleton(sp => sp.GetRequiredService<IConfiguration>().GetSection("Reporting").Get<ReportingSettings>() ?? new());
        services.AddSingleton<ReportingStore>(); return services;
    }
}
