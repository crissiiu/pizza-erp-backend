using PizzaERP.Observability;
using OpenTelemetry.Metrics;
using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Inventory.Infrastructure;
var builder=Host.CreateApplicationBuilder(args);
builder.AddPizzaTelemetry("pizza-inventory-worker");
builder.Services.AddOpenTelemetry().WithMetrics(m=>m.AddMeter("PizzaERP.Inventory"));
var connection=builder.Configuration.GetConnectionString("Inventory")??throw new InvalidOperationException("Configure Inventory DB.");
InventoryDatabase.Require(connection,builder.Configuration["Inventory:ExpectedDatabase"]??throw new InvalidOperationException("Set Inventory:ExpectedDatabase."));
builder.Services.AddSingleton(new MessageStore(connection));
builder.Services.AddSingleton<SqlStockReservationRepository>();
builder.Services.AddSingleton(builder.Configuration.GetSection("Inventory:Expiry").Get<InventoryExpirySettings>()??new());
builder.Services.AddHostedService<InventoryExpiryWorker>();
if(builder.Configuration.GetValue<bool>("Inventory:MessagingEnabled"))
{
    var group=builder.Configuration["Inventory:ConsumerGroup"]??"pizza.local.inventory";
    var bootstrap=builder.Configuration["Kafka:BootstrapServers"]??throw new InvalidOperationException("Configure Kafka.");
    builder.Services.AddSingleton<IProducer<string,string>>(_=>KafkaClients.Producer(builder.Configuration.GetSection("Kafka:Producer").Get<ProducerConfig>() is { } config ? WithBootstrap(config,bootstrap):new ProducerConfig{BootstrapServers=bootstrap}));
    builder.Services.AddHostedService<OutboxDispatcher>();
    builder.Services.AddSingleton<IHostedService>(sp=>Consumer(sp,group+".recipes.v1",["pizza.catalog.events.v1"],["ProductPublished.v1","PriceChanged.v1","RecipePublished.v1"],new RecipeProjection()));
    builder.Services.AddSingleton<IHostedService>(sp=>Consumer(sp,group+".stores.v1",["pizza.store.events.v1"],StoreScopeProjection.Types,new StoreScopeProjection()));
    builder.Services.AddSingleton<IHostedService>(sp=>Consumer(sp,group+".commands.v1",["pizza.inventory.commands.v1"],InventoryCommandHandler.Types,new InventoryCommandHandler()));
    DurableConsumer Consumer(IServiceProvider sp,string name,string[] topics,string[] types,IMessageHandler handler)
    {
        var config=builder.Configuration.GetSection("Kafka:Consumer").Get<ConsumerConfig>()??new();config.BootstrapServers=bootstrap;config.GroupId=name;
        return new(KafkaClients.Consumer(config),new(name,topics,SupportedTypes:types),sp.GetRequiredService<MessageStore>(),handler,sp.GetRequiredService<ILogger<DurableConsumer>>());
    }
}
await builder.Build().RunAsync();
static ProducerConfig WithBootstrap(ProducerConfig config,string bootstrap){config.BootstrapServers=bootstrap;return config;}
