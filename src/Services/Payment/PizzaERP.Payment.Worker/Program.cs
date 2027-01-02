using PizzaERP.Observability;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Payment.Infrastructure;
var builder=Host.CreateApplicationBuilder(args);
builder.AddPizzaTelemetry("pizza-payment-worker");
var connection=builder.Configuration.GetConnectionString("Payment")??throw new InvalidOperationException("Configure Payment DB.");
var expected=builder.Configuration["Payment:ExpectedDatabase"]??throw new InvalidOperationException("Set Payment:ExpectedDatabase.");
CodPaymentStore.RequireDatabase(connection,expected);
if(args.Contains("--initialize-cod")){await CodPaymentStore.InitializeAsync(connection,expected);return;}
var bootstrap=builder.Configuration["Kafka:BootstrapServers"]??throw new InvalidOperationException("Configure Kafka.");
var group=builder.Configuration["Payment:ConsumerGroup"]??throw new InvalidOperationException("Set Payment:ConsumerGroup per environment.");
builder.Services.AddSingleton(new MessageStore(connection));
builder.Services.AddSingleton<CodPaymentStore>();
builder.Services.AddSingleton<IProducer<string,string>>(_=>KafkaClients.Producer(new ProducerConfig{BootstrapServers=bootstrap}));
builder.Services.AddHostedService<OutboxDispatcher>();
builder.Services.AddSingleton<IHostedService>(sp=>Consumer(sp,"cod","pizza.payment.commands.v1",CodPaymentStore.Commands));
builder.Services.AddSingleton<IHostedService>(sp=>Consumer(sp,"orders","pizza.ordering.events.v1",CodPaymentStore.OrderFacts));
builder.Services.AddSingleton<IHostedService>(sp=>Consumer(sp,"stores","pizza.store.events.v1",CodPaymentStore.StoreFacts));
await builder.Build().RunAsync();
DurableConsumer Consumer(IServiceProvider sp,string role,string topic,string[] types)
{
 var config=builder.Configuration.GetSection("Kafka:Consumer").Get<ConsumerConfig>()??new();
 config.BootstrapServers=bootstrap;config.GroupId=group+"."+role;
 return new(KafkaClients.Consumer(config),new(config.GroupId,[topic],SupportedTypes:types),
  sp.GetRequiredService<MessageStore>(),sp.GetRequiredService<CodPaymentStore>(),sp.GetRequiredService<ILogger<DurableConsumer>>());
}