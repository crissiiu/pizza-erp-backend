using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Confluent.Kafka;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Kitchen.Infrastructure;
using PizzaERP.Observability;
using OpenTelemetry.Metrics;
var builder=Host.CreateApplicationBuilder(args);
builder.AddPizzaTelemetry("pizza-kitchen-worker");
builder.Services.AddOpenTelemetry().WithMetrics(m=>m.AddMeter("PizzaERP.Kitchen"));
var connection=builder.Configuration.GetConnectionString("Kitchen")??throw new InvalidOperationException("Configure Kitchen DB.");
var expected=builder.Configuration["Kitchen:ExpectedDatabase"]??throw new InvalidOperationException("Set Kitchen:ExpectedDatabase.");
KitchenStore.RequireDatabase(connection,expected);
if(args.Contains("--initialize-kitchen")){await KitchenStore.InitializeAsync(connection,expected);return;}
var bootstrap=builder.Configuration["Kafka:BootstrapServers"]??throw new InvalidOperationException("Configure Kafka.");
var group=builder.Configuration["Kitchen:ConsumerGroup"]??throw new InvalidOperationException("Set Kitchen:ConsumerGroup per environment.");
builder.Services.AddSingleton(new MessageStore(connection));
builder.Services.AddSingleton(sp=>new KitchenStore(sp.GetRequiredService<MessageStore>(),builder.Configuration.GetValue("Kitchen:DefaultCapacity",10)));
builder.Services.AddHostedService<KitchenExpiryWorker>();
builder.Services.AddHostedService<KitchenMetricsWorker>();
builder.Services.AddSingleton<IProducer<string,string>>(_=>KafkaClients.Producer(new ProducerConfig{BootstrapServers=bootstrap}));
builder.Services.AddHostedService<OutboxDispatcher>();
builder.Services.AddSingleton<IHostedService>(sp=>Consumer(sp,"commands","pizza.kitchen.commands.v1",KitchenStore.Commands));
builder.Services.AddSingleton<IHostedService>(sp=>Consumer(sp,"confirmed","pizza.ordering.events.v1",["OrderConfirmed","OrderCompleted", "OrderCancelled", "OrderOutForDelivery", "OrderReady"]));
builder.Services.AddSingleton<IHostedService>(sp=>Consumer(sp,"stores","pizza.store.events.v1",KitchenStore.StoreFacts));
await builder.Build().RunAsync();
DurableConsumer Consumer(IServiceProvider sp,string role,string topic,string[] types)
{
 var config=builder.Configuration.GetSection("Kafka:Consumer").Get<ConsumerConfig>()??new();config.BootstrapServers=bootstrap;config.GroupId=group+"."+role;
 return new(KafkaClients.Consumer(config),new(config.GroupId,[topic],SupportedTypes:types),sp.GetRequiredService<MessageStore>(),sp.GetRequiredService<KitchenStore>(),sp.GetRequiredService<ILogger<DurableConsumer>>());
}
