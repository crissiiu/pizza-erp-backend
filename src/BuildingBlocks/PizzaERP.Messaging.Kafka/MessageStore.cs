using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
namespace PizzaERP.Messaging.Kafka;

// Each service supplies a connection restricted to its own database. No shared business tables.
public sealed partial class MessageStore(string connectionString)
{
    public async Task<SqlConnection> OpenAsync(CancellationToken token = default)
    {
        var connection = new SqlConnection(connectionString);
        try { await connection.OpenAsync(token); return connection; }
        catch { await connection.DisposeAsync(); throw; }
    }
    public async Task InitializeAsync(CancellationToken token = default)
    {
        await using var connection = await OpenAsync(token);
        await using var command = connection.CreateCommand();
        foreach (var batch in System.Text.RegularExpressions.Regex.Split(Schema, @"(?m)^\s*GO\s*$"))
        {
            command.CommandText = batch;
            await command.ExecuteNonQueryAsync(token);
        }
    }
    public static async Task EnqueueAsync(SqlConnection connection, SqlTransaction transaction,
        string topic, IntegrationMessage message, CancellationToken token = default)
    {
        message.Validate();
        if (string.IsNullOrWhiteSpace(topic)) throw new ArgumentException("Topic required.");
        await using var command = new SqlCommand("INSERT Messaging.Outbox(Id,Topic,MessageKey,Envelope) VALUES(@id,@topic,@key,@body)", connection, transaction);
        command.Parameters.AddWithValue("@id", Guid.NewGuid());
        command.Parameters.AddWithValue("@topic", topic);
        command.Parameters.AddWithValue("@key", message.Key);
        command.Parameters.AddWithValue("@body", JsonSerializer.Serialize(message, IntegrationMessage.Json));
        await command.ExecuteNonQueryAsync(token);
    }
    public async Task<OutboxDelivery?> ClaimAsync(Guid owner, TimeSpan lease, CancellationToken token)
    {
        if (owner == Guid.Empty || lease < TimeSpan.FromSeconds(1)) throw new ArgumentException("Owner and positive lease required.");
        await using var connection = await OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
            ;WITH candidate AS (
              SELECT TOP(1) o.* FROM Messaging.Outbox o WITH (UPDLOCK,READPAST,ROWLOCK)
              WHERE o.SentAt IS NULL AND (o.LeaseUntil IS NULL OR o.LeaseUntil < SYSUTCDATETIME())
                AND NOT EXISTS (SELECT 1 FROM Messaging.Outbox earlier
                  WHERE earlier.Topic=o.Topic AND earlier.MessageKey=o.MessageKey
                    AND earlier.SentAt IS NULL AND earlier.DeliverySequence<o.DeliverySequence)
              ORDER BY o.DeliverySequence)
            UPDATE candidate SET LeaseOwner=@owner,LeaseUntil=DATEADD(second,@seconds,SYSUTCDATETIME()),Attempts=Attempts+1
            OUTPUT inserted.Id,inserted.Topic,inserted.MessageKey,inserted.Envelope;
            """;
        command.Parameters.AddWithValue("@owner", owner);
        command.Parameters.AddWithValue("@seconds", (int)lease.TotalSeconds);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)) : null;
    }
    public async Task MarkSentAsync(Guid id, Guid owner, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Messaging.Outbox SET SentAt=SYSUTCDATETIME(),LeaseUntil=NULL,LeaseOwner=NULL WHERE Id=@id AND LeaseOwner=@owner AND SentAt IS NULL";
        command.Parameters.AddWithValue("@id", id); command.Parameters.AddWithValue("@owner", owner);
        if (await command.ExecuteNonQueryAsync(token) != 1) throw new InvalidOperationException("Outbox lease lost; delivery may be repeated.");
    }
    // Serializes duplicate deliveries across replicas. The effect and reply outbox share this transaction.
    public async Task<bool> ProcessAsync(string consumer, IntegrationMessage message,
        Func<SqlConnection, SqlTransaction, IntegrationMessage, CancellationToken, Task> effect, CancellationToken token = default)
    {
        message.Validate();
        await using var connection = await OpenAsync(token);
        // Never inherit a previous pooled tenant context when a handler accesses RLS business tables.
        await using (var context = new SqlCommand("EXEC sys.sp_set_session_context @key=N'TenantId',@value=@tenant", connection))
        {
            context.Parameters.AddWithValue("@tenant", message.TenantId);
            await context.ExecuteNonQueryAsync(token);
        }
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, token);
        await using var check = new SqlCommand("SELECT 1 FROM Messaging.Inbox WITH (UPDLOCK,HOLDLOCK) WHERE Consumer=@consumer AND TenantId=@tenant AND MessageId=@message", connection, transaction);
        check.Parameters.AddWithValue("@consumer", consumer); check.Parameters.AddWithValue("@tenant", message.TenantId); check.Parameters.AddWithValue("@message", message.MessageId);
        if (await check.ExecuteScalarAsync(token) is not null) { await transaction.CommitAsync(token); return false; }
        await effect(connection, transaction, message, token);
        await using var insert = new SqlCommand("INSERT Messaging.Inbox(Consumer,TenantId,MessageId) VALUES(@consumer,@tenant,@message)", connection, transaction);
        insert.Parameters.AddWithValue("@consumer", consumer); insert.Parameters.AddWithValue("@tenant", message.TenantId); insert.Parameters.AddWithValue("@message", message.MessageId);
        await insert.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
        return true;
    }
    public async Task QuarantineAsync(string consumer, string topic, int partition, long offset,
        string? envelope, CancellationToken token, string? key = null, string reason = "invalid-envelope", int attempts = 0)
    {
        await using var c = await OpenAsync(token);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        await using var command = new SqlCommand("""
            IF NOT EXISTS(SELECT 1 FROM Messaging.Quarantine WITH(UPDLOCK,HOLDLOCK)
              WHERE Consumer=@consumer AND Topic=@topic AND PartitionId=@partition AND OffsetId=@offset)
              INSERT Messaging.Quarantine(Consumer,Topic,PartitionId,OffsetId,Envelope,MessageKey,Reason,Attempts)
              VALUES(@consumer,@topic,@partition,@offset,@body,@key,@reason,@attempts);
            """, c, tx);
        command.Parameters.AddWithValue("@consumer", consumer); command.Parameters.AddWithValue("@topic", topic);
        command.Parameters.AddWithValue("@partition", partition); command.Parameters.AddWithValue("@offset", offset);
        command.Parameters.AddWithValue("@body", (object?)envelope ?? DBNull.Value);
        command.Parameters.AddWithValue("@key", (object?)key ?? DBNull.Value);
        command.Parameters.AddWithValue("@reason", reason); command.Parameters.AddWithValue("@attempts", attempts);
        await command.ExecuteNonQueryAsync(token); await tx.CommitAsync(token);
    }
    private static string Schema
    {
        get
        {
            using var stream = typeof(MessageStore).Assembly.GetManifestResourceStream("Messaging.Schema")
                ?? throw new InvalidOperationException("Missing messaging schema resource.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
}
public sealed record OutboxDelivery(Guid Id, string Topic, string Key, string Envelope);
