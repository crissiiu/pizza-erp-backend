using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Metrics;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Notification.Application;
using PizzaERP.Notification.Infrastructure;
using PizzaERP.Observability;
var builder = Host.CreateApplicationBuilder(args);
builder.AddPizzaTelemetry("pizza-notification-worker");
var connection = builder.Configuration.GetConnectionString("Notification") ?? throw new InvalidOperationException("Configure Notification DB.");
var expected = builder.Configuration["Notification:ExpectedDatabase"] ?? throw new InvalidOperationException("Set Notification:ExpectedDatabase.");
NotificationStore.RequireDatabase(connection, expected);
if (args.Contains("--initialize-notification")) { await NotificationStore.InitializeAsync(connection, expected); return; }
builder.Services.AddNotificationCore(builder.Configuration);
builder.Services.AddOpenTelemetry().WithMetrics(m => m.AddMeter("PizzaERP.Notification"));
var bootstrap = builder.Configuration["Kafka:BootstrapServers"] ?? throw new InvalidOperationException("Configure Kafka.");
var group = builder.Configuration["Notification:ConsumerGroup"] ?? throw new InvalidOperationException("Set Notification:ConsumerGroup per environment.");
var allowHttp = builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Notification:AllowHttpDevelopment");
Uri? endpoint = Uri.TryCreate(builder.Configuration["Notification:ProviderEndpoint"], UriKind.Absolute, out var configured) ? configured : null;
builder.Services.AddHttpClient("delivery", c => c.Timeout = TimeSpan.FromSeconds(5)).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddSingleton<INotificationProvider>(sp => new NotificationProvider(sp.GetRequiredService<NotificationStore>(), sp.GetRequiredService<IHttpClientFactory>().CreateClient("delivery"), endpoint, builder.Configuration["Notification:ProviderToken"], allowHttp));
builder.Services.AddHostedService<NotificationDispatcher>();
builder.Services.AddSingleton<IProducer<string, string>>(_ => { var config = builder.Configuration.GetSection("Kafka:Producer").Get<ProducerConfig>() ?? new(); config.BootstrapServers = bootstrap; return KafkaClients.Producer(config); });
builder.Services.AddHostedService<OutboxDispatcher>();
builder.Services.AddSingleton<IHostedService>(sp => Consumer(sp, "orders", "pizza.ordering.events.v1", NotificationStore.OrderFacts));
builder.Services.AddSingleton<IHostedService>(sp => Consumer(sp, "stores", "pizza.store.events.v1", NotificationStore.StoreFacts));
await builder.Build().RunAsync();
DurableConsumer Consumer(IServiceProvider sp, string role, string topic, string[] types)
{
    var config = builder.Configuration.GetSection("Kafka:Consumer").Get<ConsumerConfig>() ?? new(); config.BootstrapServers = bootstrap; config.GroupId = group + "." + role;
    return new(KafkaClients.Consumer(config), new(config.GroupId, [topic], SupportedTypes: types), sp.GetRequiredService<MessageStore>(), sp.GetRequiredService<NotificationStore>(), sp.GetRequiredService<ILogger<DurableConsumer>>());
}
