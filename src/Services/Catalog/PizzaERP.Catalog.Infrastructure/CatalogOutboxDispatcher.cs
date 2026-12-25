using System.Text.Json;
using Confluent.Kafka;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PizzaERP.Messaging.Kafka;

namespace PizzaERP.Catalog.Infrastructure;

public sealed record CatalogDispatchSettings(string ConnectionString, Guid[] Tenants, string Topic = "pizza.catalog.events.v1");

public sealed class CatalogOutboxDispatcher(CatalogDispatchSettings settings, IProducer<string, string> producer,
    ILogger<CatalogOutboxDispatcher> logger) : BackgroundService
{
    public const string Topic = "pizza.catalog.events.v1";
    private readonly Guid owner = Guid.NewGuid();

    // The deterministic mapping is a public wire contract, NOT a database primary key migration.
    public static Guid AggregateId(int productId)
    {
        if (productId <= 0) throw new ArgumentOutOfRangeException(nameof(productId));
        return Guid.Parse($"00000000-0000-0000-0000-{productId:x12}");
    }

    public async Task<bool> DispatchOneAsync(Guid tenant, CancellationToken token)
    {
        if (tenant == Guid.Empty || !settings.Tenants.Contains(tenant)) throw new ArgumentException("Tenant is not configured for dispatch.");
        await using var connection = new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync(token);
        await using (var context = new SqlCommand("EXEC sys.sp_set_session_context @key=N'TenantId',@value=@tenant", connection))
        {
            context.Parameters.AddWithValue("@tenant", tenant); await context.ExecuteNonQueryAsync(token);
        }
        await using var claim = new SqlCommand("""
            SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
            ;WITH candidate AS (
              SELECT TOP(1) o.* FROM Catalog.Outbox o WITH(UPDLOCK,READPAST,ROWLOCK)
              WHERE o.TenantId=@tenant AND o.SentAt IS NULL AND (o.LeaseUntil IS NULL OR o.LeaseUntil<SYSUTCDATETIME())
                AND NOT EXISTS(SELECT 1 FROM Catalog.Outbox earlier WHERE earlier.TenantId=o.TenantId
                  AND earlier.AggregateId=o.AggregateId AND earlier.SentAt IS NULL AND earlier.DeliverySequence<o.DeliverySequence)
              ORDER BY o.DeliverySequence)
            UPDATE candidate SET LeaseOwner=@owner,LeaseUntil=DATEADD(second,60,SYSUTCDATETIME()),Attempts=Attempts+1
            OUTPUT inserted.Id,inserted.EventType,inserted.AggregateId,inserted.DeliverySequence,inserted.OccurredAtUtc,inserted.Payload;
            """, connection);
        claim.Parameters.AddWithValue("@tenant", tenant); claim.Parameters.AddWithValue("@owner", owner);
        Guid id; IntegrationMessage message;
        await using (var reader = await claim.ExecuteReaderAsync(token))
        {
            if (!await reader.ReadAsync(token)) return false;
            id = reader.GetGuid(0);
            message = new IntegrationMessage(id, reader.GetString(1), 1, tenant, AggregateId(reader.GetInt32(2)),
                reader.GetInt64(3), id, null, reader.GetDateTimeOffset(4), null,
                JsonSerializer.Deserialize<JsonElement>(reader.GetString(5)));
        }
        message.Validate();
        using var activity = MessagingTelemetry.Activities.StartActivity("catalog publish", System.Diagnostics.ActivityKind.Producer);
        activity?.SetTag("messaging.destination.name", settings.Topic);
        message = message with { TraceParent = activity?.Id };
        await producer.ProduceAsync(settings.Topic, new() { Key = message.Key, Value = JsonSerializer.Serialize(message, IntegrationMessage.Json) }, token);
        MessagingTelemetry.Published.Add(1, new KeyValuePair<string, object?>("topic", settings.Topic));
        await using var ack = new SqlCommand("""
            UPDATE Catalog.Outbox SET SentAt=SYSUTCDATETIME(),LeaseOwner=NULL,LeaseUntil=NULL
            WHERE Id=@id AND TenantId=@tenant AND LeaseOwner=@owner AND SentAt IS NULL
            """, connection);
        ack.Parameters.AddWithValue("@id", id); ack.Parameters.AddWithValue("@tenant", tenant); ack.Parameters.AddWithValue("@owner", owner);
        if (await ack.ExecuteNonQueryAsync(token) != 1) throw new InvalidOperationException("Catalog lease lost; event can be repeated.");
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (settings.Tenants.Length == 0 || settings.Tenants.Any(t => t == Guid.Empty))
            throw new InvalidOperationException("Explicit Catalog dispatch tenants required.");
        while (!stoppingToken.IsCancellationRequested)
        {
            var sent = false;
            foreach (var tenant in settings.Tenants.Distinct())
            {
                try { sent |= await DispatchOneAsync(tenant, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception error) { logger.LogError(error, "Catalog publication failed for tenant {Tenant}; lease will retry", tenant); }
            }
            await Task.Delay(sent ? 10 : 1000, stoppingToken);
        }
    }
}
