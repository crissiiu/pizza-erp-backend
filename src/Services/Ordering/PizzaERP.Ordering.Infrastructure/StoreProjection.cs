using System.Text.Json;
using Microsoft.Data.SqlClient;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Ordering.Domain;

namespace PizzaERP.Ordering.Infrastructure;

public sealed class StoreProjection(TimeProvider clock) : IMessageHandler
{
    public const string Topic = "pizza.store.events.v1";
    public static readonly string[] Types = ["StoreUpdated.v1", "StoreOpened.v1", "StoreClosed.v1"];

    public static async Task InitializeAsync(string connectionString, string expectedDatabase, CancellationToken token = default)
    {
        var name = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
        if (name != expectedDatabase || !name.StartsWith("PizzaERP_Ordering", StringComparison.Ordinal))
            throw new InvalidOperationException("Explicit PizzaERP_Ordering database required.");
        await new MessageStore(connectionString).InitializeAsync(token);
        await using var c = new SqlConnection(connectionString); await c.OpenAsync(token);
        await using var cmd = new SqlCommand("""
            IF SCHEMA_ID('Ordering') IS NULL EXEC('CREATE SCHEMA Ordering');
            IF OBJECT_ID('Ordering.StoreProjection') IS NULL
            CREATE TABLE Ordering.StoreProjection(
                TenantId uniqueidentifier NOT NULL, StoreId uniqueidentifier NOT NULL,
                Version bigint NOT NULL, Snapshot nvarchar(max) NOT NULL,
                VerifiedAt datetimeoffset NOT NULL, ReceivedAt datetimeoffset NOT NULL,
                CONSTRAINT PK_OrderingStoreProjection PRIMARY KEY(TenantId,StoreId),
                CONSTRAINT CK_OrderingStoreProjection CHECK(ISJSON(Snapshot)=1 AND Version>0));
            """, c);
        await cmd.ExecuteNonQueryAsync(token);
    }

    public async Task HandleAsync(SqlConnection connection, SqlTransaction transaction, IntegrationMessage message, CancellationToken token)
    {
        StoreView store;
        DateTimeOffset verifiedAt;
        try
        {
            if (!Types.Contains(message.Type)) throw new InvalidDataException("Unsupported Store event.");
            Require(message.Payload, "store", "verifiedAt");
            var element = message.Payload.GetProperty("store");
            Require(element, "id", "tenantId", "storeNumber", "version", "isOpen", "definition");
            var definition = element.GetProperty("definition");
            Require(definition, "code", "name", "timeZoneId", "hours", "capabilities");
            foreach (var hours in definition.GetProperty("hours").EnumerateArray()) Require(hours, "day", "opens", "closes");
            store = element.Deserialize<StoreView>(IntegrationMessage.Json) ?? throw new InvalidDataException("Missing snapshot.");
            store.Validate();
            verifiedAt = message.Payload.GetProperty("verifiedAt").GetDateTimeOffset();
            if (store.Id != message.AggregateId || store.TenantId != message.TenantId || store.Version != message.AggregateVersion
                || verifiedAt == default || verifiedAt != message.OccurredAtUtc || verifiedAt > clock.GetUtcNow().AddSeconds(5)
                || (message.Type == "StoreOpened.v1" && !store.IsOpen) || (message.Type == "StoreClosed.v1" && store.IsOpen))
                throw new InvalidDataException("Store envelope/payload mismatch or future timestamp.");
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException or TimeZoneNotFoundException or InvalidTimeZoneException)
        { throw new InvalidDataException("Malformed Store snapshot.", e); }

        var body = JsonSerializer.Serialize(store, IntegrationMessage.Json);
        await using var current = new SqlCommand("SELECT Version,Snapshot,VerifiedAt FROM Ordering.StoreProjection WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@tenant AND StoreId=@id", connection, transaction);
        current.Parameters.AddWithValue("@tenant", store.TenantId); current.Parameters.AddWithValue("@id", store.Id);
        bool exists;
        await using (var reader = await current.ExecuteReaderAsync(token))
        {
            exists = await reader.ReadAsync(token);
            if (exists)
            {
                var version = reader.GetInt64(0);
                if (version > store.Version) return;
                if (version == store.Version)
                {
                    if (reader.GetString(1) != body) throw new InvalidDataException("Conflicting snapshot at same Store version.");
                    if (reader.GetDateTimeOffset(2) >= verifiedAt) return;
                }
                else if (reader.GetDateTimeOffset(2) > verifiedAt)
                    throw new InvalidDataException("Store clock moved backwards; reconcile before admitting orders.");
            }
        }
        await using var cmd = new SqlCommand(exists
            ? "UPDATE Ordering.StoreProjection SET Version=@version,Snapshot=@body,VerifiedAt=@verified,ReceivedAt=SYSUTCDATETIME() WHERE TenantId=@tenant AND StoreId=@id"
            : "INSERT Ordering.StoreProjection(TenantId,StoreId,Version,Snapshot,VerifiedAt,ReceivedAt) VALUES(@tenant,@id,@version,@body,@verified,SYSUTCDATETIME())", connection, transaction);
        cmd.Parameters.AddWithValue("@tenant", store.TenantId); cmd.Parameters.AddWithValue("@id", store.Id);
        cmd.Parameters.AddWithValue("@version", store.Version); cmd.Parameters.AddWithValue("@body", body); cmd.Parameters.AddWithValue("@verified", verifiedAt);
        await cmd.ExecuteNonQueryAsync(token);
    }

    private static void Require(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object || names.Any(n => !element.TryGetProperty(n, out _)))
            throw new InvalidDataException("Required Store payload field missing.");
    }

    // Task 10 must invoke this inside its order persistence transaction. The row lock prevents a local close
    // from being applied between this decision and that transaction's commit. Kafka still has bounded propagation lag.
    public static async Task<StoreAdmission> CheckAdmissionAsync(SqlConnection connection, SqlTransaction transaction,
        Guid tenant, Guid storeId, DateTimeOffset now, TimeSpan maxAge, string capability, CancellationToken token = default)
    {
        await using var cmd = new SqlCommand("SELECT Snapshot,VerifiedAt FROM Ordering.StoreProjection WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@tenant AND StoreId=@id", connection, transaction);
        cmd.Parameters.AddWithValue("@tenant", tenant); cmd.Parameters.AddWithValue("@id", storeId);
        await using var reader = await cmd.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? StoreAvailability.Check(JsonSerializer.Deserialize<StoreView>(reader.GetString(0), IntegrationMessage.Json), reader.GetDateTimeOffset(1), now, maxAge, capability)
            : new(false, "store_projection_missing", null);
    }
}
