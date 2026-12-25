namespace PizzaERP.Messaging.Kafka;

public interface IDeliveryCheckpoint
{
    Task AfterPublishAsync(OutboxDelivery delivery, CancellationToken token);
    Task AfterDatabaseCommitAsync(IntegrationMessage message, CancellationToken token);
}
