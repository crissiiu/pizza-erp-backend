using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Store.Infrastructure;

var builder = Host.CreateApplicationBuilder(args);
var connection = builder.Configuration.GetConnectionString("Store") ?? throw new InvalidOperationException("Configure Store DB.");
builder.Services.AddSingleton(new StoreRepository(connection, TimeProvider.System));
builder.Services.AddSingleton(new MessageStore(connection));
builder.Services.AddSingleton<IProducer<string, string>>(_ => KafkaClients.Producer(
    builder.Configuration.GetSection("Kafka").Get<ProducerConfig>() ?? throw new InvalidOperationException("Configure Kafka.")));
builder.Services.AddHostedService<StoreVerificationWorker>();
builder.Services.AddHostedService<OutboxDispatcher>();
await builder.Build().RunAsync();
