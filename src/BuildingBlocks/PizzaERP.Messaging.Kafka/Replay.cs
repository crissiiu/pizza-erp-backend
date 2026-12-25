using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace PizzaERP.Messaging.Kafka;

public sealed record ReplayRequest(Guid RequestId, string Consumer, string Topic, int Partition,
    long Offset, string Actor, string Reason);

public sealed partial class MessageStore
{
    // This is an operator operation. Grant execution through a separately authenticated operator tool,
    // never an anonymous HTTP endpoint. The source, identity and payload are immutable.
    public async Task<Guid> ReplayAsync(ReplayRequest request, CancellationToken token = default)
    {
        if (request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.Actor) || request.Actor.Length > 150
            || string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 500)
            throw new ArgumentException("Replay requires a request id, actor and reason.");
        await using var connection = await OpenAsync(token);
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, token);
        await using var existing = new SqlCommand("""
            SELECT OutboxId,Consumer,Topic,PartitionId,OffsetId,Actor,Reason FROM Messaging.ReplayAudit WITH(UPDLOCK,HOLDLOCK)
            WHERE RequestId=@request
            """, connection, tx);
        existing.Parameters.AddWithValue("@request", request.RequestId);
        await using (var reader = await existing.ExecuteReaderAsync(token))
        {
            if (await reader.ReadAsync(token))
            {
                if (reader.GetString(1) != request.Consumer || reader.GetString(2) != request.Topic
                    || reader.GetInt32(3) != request.Partition || reader.GetInt64(4) != request.Offset
                    || reader.GetString(5) != request.Actor || reader.GetString(6) != request.Reason)
                    throw new InvalidOperationException("Replay request id already used for a different request.");
                return reader.GetGuid(0);
            }
        }
        await using var source = new SqlCommand("""
            SELECT Envelope,MessageKey FROM Messaging.Quarantine WITH(UPDLOCK,HOLDLOCK)
            WHERE Consumer=@consumer AND Topic=@topic AND PartitionId=@partition AND OffsetId=@offset
            """, connection, tx);
        SourceParameters(source, request);
        string body; string? key;
        await using (var reader = await source.ExecuteReaderAsync(token))
        {
            if (!await reader.ReadAsync(token) || reader.IsDBNull(0)) throw new InvalidOperationException("Replay source not found or empty.");
            body = reader.GetString(0); key = reader.IsDBNull(1) ? null : reader.GetString(1);
        }
        var message = JsonSerializer.Deserialize<IntegrationMessage>(body, IntegrationMessage.Json)
            ?? throw new InvalidDataException("Replay source is not an envelope.");
        message.Validate();
        if (key != message.Key) throw new InvalidDataException("Replay key mismatch; repair at the producer, never edit parked data.");
        var outboxId = Guid.NewGuid();
        await using var insert = new SqlCommand("""
            INSERT Messaging.Outbox(Id,Topic,MessageKey,Envelope) VALUES(@outbox,@topic,@key,@body);
            INSERT Messaging.ReplayAudit(RequestId,Consumer,Topic,PartitionId,OffsetId,Actor,Reason,MessageId,OutboxId)
            VALUES(@request,@consumer,@topic,@partition,@offset,@actor,@reason,@message,@outbox);
            """, connection, tx);
        SourceParameters(insert, request);
        insert.Parameters.AddWithValue("@request", request.RequestId); insert.Parameters.AddWithValue("@actor", request.Actor);
        insert.Parameters.AddWithValue("@reason", request.Reason); insert.Parameters.AddWithValue("@message", message.MessageId);
        insert.Parameters.AddWithValue("@outbox", outboxId); insert.Parameters.AddWithValue("@key", message.Key);
        insert.Parameters.AddWithValue("@body", body);
        await insert.ExecuteNonQueryAsync(token); await tx.CommitAsync(token);
        return outboxId;
    }

    private static void SourceParameters(SqlCommand command, ReplayRequest request)
    {
        command.Parameters.AddWithValue("@consumer", request.Consumer); command.Parameters.AddWithValue("@topic", request.Topic);
        command.Parameters.AddWithValue("@partition", request.Partition); command.Parameters.AddWithValue("@offset", request.Offset);
    }
}
