using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
namespace PizzaERP.Messaging.Kafka;

// Each service supplies a connection restricted to its own database. No shared business tables.
public sealed class MessageStore(string connectionString)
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
        command.CommandText = Schema;
        await command.ExecuteNonQueryAsync(token);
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
        await using var connection = await OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            ;WITH candidate AS (
              SELECT TOP(1) * FROM Messaging.Outbox WITH (UPDLOCK,READPAST,ROWLOCK)
              WHERE SentAt IS NULL AND (LeaseUntil IS NULL OR LeaseUntil < SYSUTCDATETIME())
              ORDER BY CreatedAt,Id)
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
    public async Task QuarantineAsync(string consumer,string topic,int partition,long offset,string? envelope,CancellationToken token)
    {
        await using var c=await OpenAsync(token);await using var command=c.CreateCommand();
        command.CommandText="""
          IF NOT EXISTS(SELECT 1 FROM Messaging.Quarantine WITH(UPDLOCK,HOLDLOCK) WHERE Consumer=@consumer AND Topic=@topic AND PartitionId=@partition AND OffsetId=@offset)
            INSERT Messaging.Quarantine(Consumer,Topic,PartitionId,OffsetId,Envelope) VALUES(@consumer,@topic,@partition,@offset,@body);
          """;
        command.Parameters.AddWithValue("@consumer",consumer);command.Parameters.AddWithValue("@topic",topic);command.Parameters.AddWithValue("@partition",partition);command.Parameters.AddWithValue("@offset",offset);command.Parameters.AddWithValue("@body",(object?)envelope??DBNull.Value);
        await using var tx=(SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable,token);command.Transaction=tx;await command.ExecuteNonQueryAsync(token);await tx.CommitAsync(token);
    }
    private const string Schema = """
        IF SCHEMA_ID('Messaging') IS NULL EXEC('CREATE SCHEMA Messaging');
        IF OBJECT_ID('Messaging.Outbox') IS NULL
        BEGIN
          CREATE TABLE Messaging.Outbox(Id uniqueidentifier NOT NULL PRIMARY KEY,Topic nvarchar(249) NOT NULL,
            MessageKey nvarchar(200) NOT NULL,Envelope nvarchar(max) NOT NULL,CreatedAt datetime2 NOT NULL DEFAULT SYSUTCDATETIME(),
            SentAt datetime2 NULL,LeaseOwner uniqueidentifier NULL,LeaseUntil datetime2 NULL,Attempts int NOT NULL DEFAULT 0);
          CREATE INDEX IX_Outbox_Pending ON Messaging.Outbox(SentAt,LeaseUntil,CreatedAt);
        END;
        IF OBJECT_ID('Messaging.Quarantine') IS NULL CREATE TABLE Messaging.Quarantine(Consumer nvarchar(150) NOT NULL,Topic nvarchar(249) NOT NULL,PartitionId int NOT NULL,OffsetId bigint NOT NULL,Envelope nvarchar(max) NULL,CreatedAt datetime2 NOT NULL DEFAULT SYSUTCDATETIME(),PRIMARY KEY(Consumer,Topic,PartitionId,OffsetId));
        IF OBJECT_ID('Messaging.Inbox') IS NULL
          CREATE TABLE Messaging.Inbox(Consumer nvarchar(150) NOT NULL,TenantId uniqueidentifier NOT NULL,MessageId uniqueidentifier NOT NULL,
            ProcessedAt datetime2 NOT NULL DEFAULT SYSUTCDATETIME(),CONSTRAINT PK_MessagingInbox PRIMARY KEY(Consumer,TenantId,MessageId));
        """;
}
public sealed record OutboxDelivery(Guid Id, string Topic, string Key, string Envelope);
