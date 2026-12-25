using System.Text.Json;
namespace PizzaERP.Messaging.Kafka;

public sealed record IntegrationMessage(Guid MessageId, string Type, int SchemaVersion,
    Guid TenantId, Guid AggregateId, long AggregateVersion, Guid CorrelationId,
    Guid? CausationId, DateTimeOffset OccurredAtUtc, string? TraceParent, JsonElement Payload)
{
    public string Key => $"{TenantId:N}:{AggregateId:N}";
    public static IntegrationMessage Create<T>(string type, Guid tenantId, Guid aggregateId,
        long version, T payload, Guid? correlationId = null, Guid? causationId = null) =>
        new(Guid.NewGuid(), type, 1, tenantId, aggregateId, version, correlationId ?? Guid.NewGuid(),
            causationId, DateTimeOffset.UtcNow, System.Diagnostics.Activity.Current?.Id,
            JsonSerializer.SerializeToElement(payload, Json));
    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web);
    public void Validate()
    {
        if (MessageId == Guid.Empty || TenantId == Guid.Empty || AggregateId == Guid.Empty || CorrelationId == Guid.Empty
            || OccurredAtUtc == default || SchemaVersion != 1 || AggregateVersion < 1 || string.IsNullOrWhiteSpace(Type)
            || Payload.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Invalid integration envelope.");
    }
}
