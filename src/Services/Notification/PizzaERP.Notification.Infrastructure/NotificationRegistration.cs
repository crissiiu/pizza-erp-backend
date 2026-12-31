using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Notification.Application;
namespace PizzaERP.Notification.Infrastructure;
public static class NotificationRegistration
{
    public static IServiceCollection AddNotificationCore(this IServiceCollection services, IConfiguration config)
    {
        services.AddDataProtection().SetApplicationName("PizzaERP.Notification");
        services.AddOptions<KeyManagementOptions>().Configure<IConfiguration>((options, effective) =>
        {
            var directory = effective["Notification:KeyDirectory"];
            if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory)) throw new InvalidOperationException("Set an absolute shared private Notification:KeyDirectory for API and worker.");
            Directory.CreateDirectory(directory);
            options.XmlRepository = new FileSystemXmlRepository(new DirectoryInfo(directory), Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
        });
        services.AddSingleton(sp => sp.GetRequiredService<IConfiguration>().GetSection("Notification").Get<NotificationSettings>() ?? new());
        services.AddSingleton(sp =>
        {
            var effective = sp.GetRequiredService<IConfiguration>();
            var connection = effective.GetConnectionString("Notification") ?? throw new InvalidOperationException("Configure Notification DB.");
            var expected = effective["Notification:ExpectedDatabase"] ?? throw new InvalidOperationException("Set Notification:ExpectedDatabase.");
            NotificationStore.RequireDatabase(connection, expected); return new MessageStore(connection);
        });
        services.AddSingleton<IRecipientProtector, RecipientProtector>(); services.AddSingleton<NotificationStore>(); return services;
    }
}
