using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Confluent.Kafka;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Ordering.Infrastructure;

var builder = Host.CreateApplicationBuilder(args);
var connection = builder.Configuration.GetConnectionString("Ordering") ?? throw new InvalidOperationException("Configure Ordering DB.");
if (args.Contains("--initialize-store-projection"))
{
    await StoreProjection.InitializeAsync(connection, builder.Configuration["Ordering:ExpectedDatabase"] ?? throw new InvalidOperationException("Set Ordering:ExpectedDatabase."));
    return;
}
var group = builder.Configuration["StoreProjection:Group"] ?? throw new InvalidOperationException("Set explicit StoreProjection:Group, e.g. pizza.local.ordering.store.v1.");
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(new MessageStore(connection));
builder.Services.AddSingleton<IMessageHandler, StoreProjection>();
builder.Services.AddSingleton(new ConsumerSettings(group, [StoreProjection.Topic], SupportedTypes: StoreProjection.Types));
builder.Services.AddSingleton<IConsumer<string, string>>(_ =>
{
    var config = builder.Configuration.GetSection("Kafka").Get<ConsumerConfig>() ?? throw new InvalidOperationException("Configure Kafka.");
    config.GroupId = group;
    return KafkaClients.Consumer(config);
});
builder.Services.AddHostedService<DurableConsumer>();
await builder.Build().RunAsync();
