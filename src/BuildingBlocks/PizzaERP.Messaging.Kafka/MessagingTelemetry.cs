using System.Diagnostics;
using System.Diagnostics.Metrics;
namespace PizzaERP.Messaging.Kafka;
public static class MessagingTelemetry
{
 public static readonly ActivitySource Activities=new("PizzaERP.Messaging");
 public static readonly Meter Meter=new("PizzaERP.Messaging");
 public static readonly Counter<long> Published=Meter.CreateCounter<long>("pizza.messaging.published");
 public static readonly Counter<long> Processed=Meter.CreateCounter<long>("pizza.messaging.processed");
 public static readonly Counter<long> Duplicates=Meter.CreateCounter<long>("pizza.messaging.duplicates");
 public static readonly Counter<long> Parked=Meter.CreateCounter<long>("pizza.messaging.parked");
 public static readonly Counter<long> Failures=Meter.CreateCounter<long>("pizza.messaging.failures");
}
