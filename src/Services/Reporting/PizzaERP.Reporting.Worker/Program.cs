using Confluent.Kafka;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Observability;
using PizzaERP.Reporting.Infrastructure;
using OpenTelemetry.Metrics;
var builder = Host.CreateApplicationBuilder(args); builder.AddPizzaTelemetry("pizza-reporting-worker");
var connection = builder.Configuration.GetConnectionString("Reporting") ?? throw new InvalidOperationException("Configure Reporting DB");
var expected = builder.Configuration["Reporting:ExpectedDatabase"] ?? throw new InvalidOperationException("Set expected Reporting DB");
ReportingStore.RequireDatabase(connection, expected);
if (args.Contains("--initialize-reporting")) { await ReportingStore.InitializeAsync(connection, expected); return; }
builder.Services.AddReportingCore();
builder.Services.AddOpenTelemetry().WithMetrics(m => m.AddMeter("PizzaERP.Reporting"));
if (builder.Configuration.GetValue<bool>("Reporting:Enabled"))
{
    builder.Services.AddHostedService<ReportingObserver>();
    var bootstrap = builder.Configuration["Kafka:BootstrapServers"] ?? throw new InvalidOperationException("Configure Kafka");
    var group = builder.Configuration["Reporting:ConsumerGroup"] ?? throw new InvalidOperationException("Set Reporting consumer group per environment");
    foreach (var source in FactNormalizer.Sources.Append("store"))
    {
        var owner = source; builder.Services.AddSingleton<IHostedService>(sp =>
        {
            var config = builder.Configuration.GetSection("Kafka:Consumer").Get<ConsumerConfig>() ?? new(); config.BootstrapServers = bootstrap; config.GroupId = group + "." + owner;
            string[] types = owner == "store" ? ["StoreUpdated.v1", "StoreOpened.v1", "StoreClosed.v1"] : FactNormalizer.Types[owner];
            return new DurableConsumer(KafkaClients.Consumer(config), new(config.GroupId, [$"pizza.{owner}.events.v1"], SupportedTypes: types), sp.GetRequiredService<MessageStore>(), new ReportingHandler(sp.GetRequiredService<ReportingStore>(), owner), sp.GetRequiredService<ILogger<DurableConsumer>>());
        });
    }
}
await builder.Build().RunAsync();
