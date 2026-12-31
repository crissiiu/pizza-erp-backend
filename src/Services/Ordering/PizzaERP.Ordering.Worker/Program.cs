using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Confluent.Kafka;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Ordering.Infrastructure;

var builder = Host.CreateApplicationBuilder(args);
var connection = builder.Configuration.GetConnectionString("Ordering") ?? throw new InvalidOperationException("Configure Ordering DB.");
var expected = builder.Configuration["Ordering:ExpectedDatabase"] ?? throw new InvalidOperationException("Set Ordering:ExpectedDatabase.");
CheckoutStore.RequireDatabase(connection, expected);
if (args.Contains("--initialize-ordering")) { await CheckoutStore.InitializeAsync(connection, expected); return; }
if (args.Contains("--initialize-store-projection")) { await StoreProjection.InitializeAsync(connection, expected); return; }
var group = builder.Configuration["Ordering:ConsumerGroup"] ?? builder.Configuration["StoreProjection:Group"]
    ?? throw new InvalidOperationException("Set explicit Ordering:ConsumerGroup for the environment.");
var bootstrap = builder.Configuration["Kafka:BootstrapServers"] ?? throw new InvalidOperationException("Configure Kafka.");
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(new MessageStore(connection));
builder.Services.AddSingleton<CheckoutStore>();
builder.Services.AddHostedService<CheckoutDeadlineWorker>();
builder.Services.AddSingleton<IProducer<string, string>>(_ =>
{
    var config = builder.Configuration.GetSection("Kafka:Producer").Get<ProducerConfig>() ?? new();
    config.BootstrapServers = bootstrap;
    return KafkaClients.Producer(config);
});
builder.Services.AddHostedService<OutboxDispatcher>();
builder.Services.AddSingleton<IHostedService>(sp => Consumer(sp, "stores", StoreProjection.Topic, StoreProjection.Types,
    new StoreProjection(TimeProvider.System)));
foreach (var owner in new[] { "inventory", "payment", "kitchen", "promotion" })
{
    var source = owner;
    var types = CheckoutStore.Facts.Where(t => source == "inventory" ? t.StartsWith("Inventory", StringComparison.Ordinal)
        : source == "payment" ? t.StartsWith("Payment", StringComparison.Ordinal) || t == "RefundCompleted"
        : source == "promotion" ? t.StartsWith("Promotion", StringComparison.Ordinal)
        : t.StartsWith("Kitchen", StringComparison.Ordinal) || t == "HandedOver").ToArray();
    builder.Services.AddSingleton<IHostedService>(sp => Consumer(sp, source, $"pizza.{source}.events.v1", types,
        sp.GetRequiredService<CheckoutStore>()));
}
await builder.Build().RunAsync();

DurableConsumer Consumer(IServiceProvider sp, string role, string topic, string[] types, IMessageHandler handler)
{
    var config = builder.Configuration.GetSection("Kafka:Consumer").Get<ConsumerConfig>()
        ?? builder.Configuration.GetSection("Kafka").Get<ConsumerConfig>() ?? new();
    config.BootstrapServers = bootstrap; config.GroupId = group + "." + role;
    return new(KafkaClients.Consumer(config), new(config.GroupId, [topic], SupportedTypes: types),
        sp.GetRequiredService<MessageStore>(), handler, sp.GetRequiredService<ILogger<DurableConsumer>>());
}
