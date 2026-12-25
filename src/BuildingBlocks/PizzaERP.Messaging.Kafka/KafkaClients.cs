using Confluent.Kafka;
namespace PizzaERP.Messaging.Kafka;
public static class KafkaClients
{
 public static IProducer<string,string> Producer(ProducerConfig config)
 {
  config.EnableIdempotence=true;config.Acks=Acks.All;
  config.MessageTimeoutMs ??=15000;
  return new ProducerBuilder<string,string>(config).Build();
 }
 public static IConsumer<string,string> Consumer(ConsumerConfig config)
 {
  config.EnableAutoCommit=false;config.EnableAutoOffsetStore=false;
  config.AutoOffsetReset ??=AutoOffsetReset.Earliest;
  return new ConsumerBuilder<string,string>(config).Build();
 }
}
