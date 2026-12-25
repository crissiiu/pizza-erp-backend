using PizzaERP.Observability;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PizzaERP.Messaging.Kafka;
var builder=Host.CreateApplicationBuilder(args);
builder.AddPizzaTelemetry("pizza-payment-worker");
builder.Services.AddSingleton(new MessageStore(builder.Configuration["ConnectionStrings:Payment"] ?? throw new InvalidOperationException("Configure Payment database credentials.")));
builder.Services.AddSingleton<IProducer<string,string>>(_=>new ProducerBuilder<string,string>(new ProducerConfig {
 BootstrapServers=builder.Configuration["Kafka:BootstrapServers"] ?? "localhost:19092",EnableIdempotence=true,Acks=Acks.All,MessageTimeoutMs=15000
}).Build());
builder.Services.AddHostedService<OutboxDispatcher>();
await builder.Build().RunAsync();
