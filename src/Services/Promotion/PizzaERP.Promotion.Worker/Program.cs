using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Metrics;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Observability;
using PizzaERP.Promotion.Application;
using PizzaERP.Promotion.Infrastructure;
var builder = Host.CreateApplicationBuilder(args);
builder.AddPizzaTelemetry("pizza-promotion-worker");
builder.Services.AddOpenTelemetry().WithMetrics(m => m.AddMeter("PizzaERP.Promotion"));
var connection = builder.Configuration.GetConnectionString("Promotion") ?? throw new InvalidOperationException("Configure Promotion DB.");
var expected = builder.Configuration["Promotion:ExpectedDatabase"] ?? throw new InvalidOperationException("Set Promotion:ExpectedDatabase.");
PromotionStore.RequireDatabase(connection, expected);
if (args.Contains("--initialize-promotion")) { await PromotionStore.InitializeAsync(connection, expected); return; }
var bootstrap = builder.Configuration["Kafka:BootstrapServers"] ?? throw new InvalidOperationException("Configure Kafka.");
var group = builder.Configuration["Promotion:ConsumerGroup"] ?? throw new InvalidOperationException("Set Promotion:ConsumerGroup per environment.");
builder.Services.AddSingleton(new MessageStore(connection)); builder.Services.AddSingleton(new PromotionSettings(builder.Configuration.GetValue<bool>("Promotion:Enabled"))); builder.Services.AddSingleton<PromotionStore>();
builder.Services.AddHostedService<PromotionExpiryWorker>();
builder.Services.AddSingleton<IProducer<string, string>>(_ => { var config = builder.Configuration.GetSection("Kafka:Producer").Get<ProducerConfig>() ?? new(); config.BootstrapServers = bootstrap; return KafkaClients.Producer(config); });
builder.Services.AddHostedService<OutboxDispatcher>();
builder.Services.AddSingleton<IHostedService>(sp => Consumer(sp, "commands", "pizza.promotion.commands.v1", PromotionStore.Commands));
builder.Services.AddSingleton<IHostedService>(sp => Consumer(sp, "stores", "pizza.store.events.v1", PromotionStore.StoreFacts));
await builder.Build().RunAsync();
DurableConsumer Consumer(IServiceProvider sp, string role, string topic, string[] types)
{
    var config = builder.Configuration.GetSection("Kafka:Consumer").Get<ConsumerConfig>() ?? new(); config.BootstrapServers = bootstrap; config.GroupId = group + "." + role;
    return new(KafkaClients.Consumer(config), new(config.GroupId, [topic], SupportedTypes: types), sp.GetRequiredService<MessageStore>(), sp.GetRequiredService<PromotionStore>(), sp.GetRequiredService<ILogger<DurableConsumer>>());
}
