using System.Text.Json;
using Confluent.Kafka;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace PizzaERP.Messaging.Kafka;
public interface IMessageHandler
{
 Task HandleAsync(SqlConnection connection,SqlTransaction transaction,IntegrationMessage message,CancellationToken token);
}
public sealed record ConsumerSettings(string Group, string[] Topics, int MaxAttempts = 5,
 TimeSpan? RetryDelay = null, string[]? SupportedTypes = null);
public sealed class DurableConsumer(IConsumer<string,string> consumer,ConsumerSettings settings,
 MessageStore store,IMessageHandler handler,ILogger<DurableConsumer> logger, IDeliveryCheckpoint? checkpoint = null):BackgroundService
{
 protected override async Task ExecuteAsync(CancellationToken stoppingToken)
 {
  if (settings.MaxAttempts < 1 || settings.RetryDelay < TimeSpan.Zero) throw new ArgumentException("Invalid retry settings.");
  await Task.Yield();consumer.Subscribe(settings.Topics);
  try
  {
   while(!stoppingToken.IsCancellationRequested)
   {
    ConsumeResult<string,string> record;
    try{record=consumer.Consume(stoppingToken);}
    catch(ConsumeException e){logger.LogError(e,"Kafka consume failed");await Task.Delay(2000,stoppingToken);continue;}
    var attempt=0;
    while(!stoppingToken.IsCancellationRequested)
    {
     try
     {
      IntegrationMessage message;
      try
      {
       message=JsonSerializer.Deserialize<IntegrationMessage>(record.Message.Value??"null",IntegrationMessage.Json)??throw new InvalidDataException("Empty envelope");
       message.Validate();if(record.Message.Key!=message.Key)throw new InvalidDataException("Partition key does not match envelope");
       if(settings.SupportedTypes is not null && !settings.SupportedTypes.Contains(message.Type, StringComparer.Ordinal))
        throw new InvalidDataException("Unsupported message type: " + message.Type);
      }
      catch(Exception e) when(e is JsonException or InvalidDataException)
      {
       // Durable parking for structurally invalid input. No business success is emitted.
       await store.QuarantineAsync(settings.Group,record.Topic,record.Partition.Value,record.Offset.Value,
        record.Message.Value,stoppingToken,record.Message.Key,"invalid-or-unsupported-envelope",attempt);
       MessagingTelemetry.Parked.Add(1);
       consumer.Commit(record);logger.LogError("Invalid message quarantined: {Topic}/{Partition}/{Offset}",record.Topic,record.Partition,record.Offset);break;
      }
      var parentValue=record.Message.Headers?.LastOrDefault(x=>x.Key=="traceparent")?.GetValueBytes();
      System.Diagnostics.ActivityContext.TryParse(parentValue is null?message.TraceParent:System.Text.Encoding.UTF8.GetString(parentValue),null,out var parent);
      using var activity=MessagingTelemetry.Activities.StartActivity("kafka process",System.Diagnostics.ActivityKind.Consumer,parent);
      var applied=await store.ProcessAsync(settings.Group,message,handler.HandleAsync,stoppingToken);
      if(applied)MessagingTelemetry.Processed.Add(1);else MessagingTelemetry.Duplicates.Add(1);
      if(checkpoint is not null)await checkpoint.AfterDatabaseCommitAsync(message,stoppingToken);
      consumer.Commit(record);break;
     }
     catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){throw;}
     catch(Exception error)
     {
      attempt++;MessagingTelemetry.Failures.Add(1);
      logger.LogError(error,"Record blocked at {Topic}/{Partition}/{Offset}, attempt {Attempt}",record.Topic,record.Partition,record.Offset,attempt);
      if(error is InvalidDataException || attempt >= settings.MaxAttempts)
      {
       // The business transaction has rolled back (or Inbox already protects a committed effect).
       // Parking must commit durably before advancing the Kafka offset.
       await store.QuarantineAsync(settings.Group,record.Topic,record.Partition.Value,record.Offset.Value,
        record.Message.Value,stoppingToken,record.Message.Key,
        error is InvalidDataException ? "permanent-handler-error" : "retry-exhausted",attempt);
       MessagingTelemetry.Parked.Add(1);
       logger.LogCritical("Message parked; operator action required at {Topic}/{Partition}/{Offset}",record.Topic,record.Partition,record.Offset);
       consumer.Commit(record);break;
      }
      consumer.Pause(consumer.Assignment);
      var until=DateTimeOffset.UtcNow.Add(settings.RetryDelay ?? TimeSpan.FromSeconds(Math.Min(30,Math.Pow(2,Math.Min(attempt,5)))+Random.Shared.NextDouble()));
      // Poll even while paused, so retry delays do not cause max.poll.interval rebalance loops.
      while(DateTimeOffset.UtcNow<until && !stoppingToken.IsCancellationRequested)
      {
       try
       {
        var buffered=consumer.Consume(TimeSpan.FromMilliseconds(100));
        if(buffered is not null){consumer.Seek(buffered.TopicPartitionOffset);consumer.Pause(consumer.Assignment);}
       }
       catch(ConsumeException e){logger.LogWarning(e,"Kafka unavailable during retry polling");}
       if(!consumer.Assignment.Contains(record.TopicPartition))break;
       await Task.Delay(20,stoppingToken);
      }
      if(!consumer.Assignment.Contains(record.TopicPartition))break; // New owner will redeliver from committed offset.
     }
    }
    if(consumer.Assignment.Count>0)consumer.Resume(consumer.Assignment);
   }
  }
  catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){}
  finally{consumer.Close();consumer.Dispose();}
 }
}
