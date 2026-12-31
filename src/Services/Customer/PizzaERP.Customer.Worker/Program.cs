using Confluent.Kafka;
using OpenTelemetry.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Customer.Application;
using PizzaERP.Customer.Infrastructure;
using PizzaERP.Observability;
var builder = Host.CreateApplicationBuilder(args);
builder.AddPizzaTelemetry("pizza-customer-worker");
builder.Services.AddOpenTelemetry().WithMetrics(m => m.AddMeter("PizzaERP.Customer"));
var connection = builder.Configuration.GetConnectionString("Customer") ?? throw new InvalidOperationException("Configure Customer DB.");
var expected = builder.Configuration["Customer:ExpectedDatabase"] ?? throw new InvalidOperationException("Set Customer:ExpectedDatabase.");
CustomerStore.RequireDatabase(connection, expected);
if (args.Contains("--initialize-customer")) { await CustomerStore.InitializeAsync(connection, expected); return; }
var group = builder.Configuration["Customer:ConsumerGroup"] ?? throw new InvalidOperationException("Set Customer:ConsumerGroup per environment.");
var bootstrap = builder.Configuration["Kafka:BootstrapServers"] ?? throw new InvalidOperationException("Configure Kafka.");
builder.Services.AddSingleton(new MessageStore(connection));
builder.Services.AddSingleton(new CustomerSettings(builder.Configuration.GetValue<bool>("Customer:LoyaltyEnabled")));
builder.Services.AddSingleton<CustomerStore>();
builder.Services.AddHostedService<LoyaltyReconciliationWorker>();
builder.Services.AddSingleton<IProducer<string, string>>(_ => KafkaClients.Producer(new ProducerConfig { BootstrapServers = bootstrap }));
builder.Services.AddHostedService<OutboxDispatcher>();
builder.Services.AddSingleton<IHostedService>(sp => Consumer(sp, "orders", "pizza.ordering.events.v1", CustomerStore.OrderFacts));
builder.Services.AddSingleton<IHostedService>(sp => Consumer(sp, "money", "pizza.payment.events.v1", CustomerStore.PaymentFacts));
await builder.Build().RunAsync();
DurableConsumer Consumer(IServiceProvider sp, string role, string topic, string[] types)
{
    var config = builder.Configuration.GetSection("Kafka:Consumer").Get<ConsumerConfig>() ?? new(); config.BootstrapServers = bootstrap; config.GroupId = group + "." + role;
    return new(KafkaClients.Consumer(config), new(config.GroupId, [topic], SupportedTypes: types), sp.GetRequiredService<MessageStore>(), sp.GetRequiredService<CustomerStore>(), sp.GetRequiredService<ILogger<DurableConsumer>>());
}
