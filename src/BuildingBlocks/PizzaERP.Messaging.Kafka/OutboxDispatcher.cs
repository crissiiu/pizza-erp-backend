using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace PizzaERP.Messaging.Kafka;

public sealed class OutboxDispatcher(MessageStore store, IProducer<string, string> producer, ILogger<OutboxDispatcher> logger, IDeliveryCheckpoint? checkpoint = null) : BackgroundService
{
    private readonly Guid owner = Guid.NewGuid();
    public async Task<bool> DispatchOneAsync(CancellationToken token)
    {
        var delivery = await store.ClaimAsync(owner, TimeSpan.FromSeconds(60), token);
        if (delivery is null) return false;
        var envelope=System.Text.Json.JsonSerializer.Deserialize<IntegrationMessage>(delivery.Envelope,IntegrationMessage.Json)
            ?? throw new InvalidDataException("Empty outbox envelope.");
        envelope.Validate();
        if (envelope.Key != delivery.Key) throw new InvalidDataException("Outbox key does not match envelope.");
        System.Diagnostics.ActivityContext.TryParse(envelope.TraceParent,null,out var parent);
        using var activity=MessagingTelemetry.Activities.StartActivity("kafka publish",System.Diagnostics.ActivityKind.Producer,parent);
        activity?.SetTag("messaging.destination.name",delivery.Topic);
        var headers=new Headers();
        if(activity?.Id is string traceId)headers.Add("traceparent",System.Text.Encoding.UTF8.GetBytes(traceId));
        await producer.ProduceAsync(delivery.Topic, new() { Key = delivery.Key, Value = delivery.Envelope,Headers=headers }, token);
        MessagingTelemetry.Published.Add(1,new KeyValuePair<string,object?>("topic",delivery.Topic));
        if (checkpoint is not null) await checkpoint.AfterPublishAsync(delivery, token);
        await store.MarkSentAsync(delivery.Id, owner, token);
        return true;
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { if (!await DispatchOneAsync(stoppingToken)) await Task.Delay(250, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { logger.LogError(error,"Outbox delivery failed; lease will expire and retry"); await Task.Delay(2000, stoppingToken); }
        }
    }
}
