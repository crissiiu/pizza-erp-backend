using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using PizzaERP.Messaging.Kafka;

if (args.Length < 1 || (args.Length - 1) % 2 != 0)
    throw new ArgumentException("Usage: init|enqueue|dispatch|consume|inspect|replay --database PizzaERP_MessagingLab_NAME [--name value ...]");
var options = args.Skip(1).Chunk(2).ToDictionary(p => p[0], p => p[1]);
string Get(string key, string? fallback = null) => options.GetValueOrDefault("--" + key) ?? fallback ?? throw new ArgumentException("Missing --" + key);
var database = Get("database");
if (!database.StartsWith("PizzaERP_MessagingLab_", StringComparison.Ordinal) || database.Length > 100
    || database.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
    throw new ArgumentException("Lab only accepts databases prefixed PizzaERP_MessagingLab_ with ASCII letters, digits or underscore.");
var connection = new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PIZZA_LAB_SQL")
    ?? "Server=localhost;Integrated Security=true;TrustServerCertificate=true") { InitialCatalog = database };
var topic = "pizza.lab." + database.ToLowerInvariant();
var group = topic + ".effects.v1";
var bootstrap = Environment.GetEnvironmentVariable("PIZZA_TEST_KAFKA") ?? "localhost:19092";
var store = new MessageStore(connection.ConnectionString);
using var logs = LoggerFactory.Create(b => b.AddSimpleConsole());
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
Console.WriteLine($"Database={database}; Topic={topic}; Group={group}");
switch (args[0])
{
    case "init":
        connection.InitialCatalog = "master";
        await using (var c = new SqlConnection(connection.ConnectionString))
        {
            await c.OpenAsync();
            await using var cmd = new SqlCommand($"IF DB_ID(@name) IS NULL CREATE DATABASE [{database}]", c);
            cmd.Parameters.AddWithValue("@name", database); await cmd.ExecuteNonQueryAsync();
        }
        await store.InitializeAsync();
        await using (var c = await store.OpenAsync())
        {
            await using var cmd = new SqlCommand("""
                IF OBJECT_ID('dbo.LabEffects') IS NULL CREATE TABLE dbo.LabEffects(MessageId uniqueidentifier PRIMARY KEY,
                  TenantId uniqueidentifier NOT NULL,AggregateVersion bigint NOT NULL,AppliedAt datetime2 DEFAULT SYSUTCDATETIME());
                """, c);
            await cmd.ExecuteNonQueryAsync();
        }
        using (var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build())
        {
            try { await admin.CreateTopicsAsync([new TopicSpecification { Name = topic, NumPartitions = 3, ReplicationFactor = 1 }]); }
            catch (CreateTopicsException e) when (e.Results.All(r => r.Error.Code == ErrorCode.TopicAlreadyExists)) { }
        }
        Console.WriteLine("Initialized isolated lab. No automatic cleanup; evidence remains for inspection.");
        break;
    case "enqueue":
        var message = IntegrationMessage.Create("LabEffect.v1", Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Guid.Parse("22222222-2222-2222-2222-222222222222"), long.Parse(Get("version", "1")), new { poison = bool.Parse(Get("poison", "false")) });
        await using (var c = await store.OpenAsync())
        await using (var tx = (SqlTransaction)await c.BeginTransactionAsync())
        {
            for (var n = 0; n < int.Parse(Get("copies", "1")); n++) await MessageStore.EnqueueAsync(c, tx, topic, message);
            await tx.CommitAsync();
        }
        Console.WriteLine($"Enqueued MessageId={message.MessageId}; Key={message.Key}");
        break;
    case "dispatch":
        using (var producer = KafkaClients.Producer(new ProducerConfig { BootstrapServers = bootstrap }))
        {
            var worker = new OutboxDispatcher(store, producer, logs.CreateLogger<OutboxDispatcher>(), new CrashCheckpoint(Get("crash", "none")));
            await worker.StartAsync(stop.Token);
            try { await Task.Delay(Timeout.Infinite, stop.Token); } catch (OperationCanceledException) { }
            await worker.StopAsync(CancellationToken.None); worker.Dispose();
        }
        break;
    case "consume":
        var client = KafkaClients.Consumer(new ConsumerConfig { BootstrapServers = bootstrap, GroupId = group });
        using (var worker = new DurableConsumer(client,
            new ConsumerSettings(group, [topic], 3, TimeSpan.FromSeconds(1), ["LabEffect.v1"]), store,
            new LabHandler(bool.Parse(Get("accept-poison", "false"))), logs.CreateLogger<DurableConsumer>(), new CrashCheckpoint(Get("crash", "none"))))
        {
            await worker.StartAsync(stop.Token);
            try { await Task.Delay(Timeout.Infinite, stop.Token); } catch (OperationCanceledException) { }
            await worker.StopAsync(CancellationToken.None);
        }
        break;
    case "inspect":
        await using (var c = await store.OpenAsync())
        {
            foreach (var table in new[] { "Messaging.Outbox", "Messaging.Inbox", "Messaging.Quarantine", "Messaging.ReplayAudit", "dbo.LabEffects" })
            {
                Console.WriteLine(table);
                await using var cmd = new SqlCommand($"SELECT * FROM {table}", c);
                await using var r = await cmd.ExecuteReaderAsync();
                Console.WriteLine(string.Join(" | ", Enumerable.Range(0, r.FieldCount).Select(r.GetName)));
                while (await r.ReadAsync()) Console.WriteLine(string.Join(" | ", Enumerable.Range(0, r.FieldCount).Select(i => r.GetValue(i).ToString())));
            }
        }
        break;
    case "replay":
        var id = await store.ReplayAsync(new ReplayRequest(Guid.Parse(Get("request")), group, topic,
            int.Parse(Get("partition")), long.Parse(Get("offset")), Environment.UserName, Get("reason")));
        Console.WriteLine("Replay OutboxId=" + id);
        break;
    default: throw new ArgumentException("Unknown command.");
}

sealed class LabHandler(bool acceptPoison) : IMessageHandler
{
    public async Task HandleAsync(SqlConnection c, SqlTransaction tx, IntegrationMessage message, CancellationToken token)
    {
        if (message.Payload.GetProperty("poison").GetBoolean() && !acceptPoison)
            throw new InvalidDataException("Lab poison; restart with --accept-poison true after inspecting parking.");
        await using var cmd = new SqlCommand("INSERT dbo.LabEffects(MessageId,TenantId,AggregateVersion) VALUES(@id,@tenant,@version)", c, tx);
        cmd.Parameters.AddWithValue("@id", message.MessageId); cmd.Parameters.AddWithValue("@tenant", message.TenantId);
        cmd.Parameters.AddWithValue("@version", message.AggregateVersion); await cmd.ExecuteNonQueryAsync(token);
    }
}
sealed class CrashCheckpoint(string stage) : IDeliveryCheckpoint
{
    public Task AfterPublishAsync(OutboxDelivery delivery, CancellationToken token)
    {
        if (stage == "after-publish") { Console.WriteLine("CRASH: Kafka acknowledged; Outbox not marked sent. " + delivery.Id); Environment.Exit(77); }
        return Task.CompletedTask;
    }
    public Task AfterDatabaseCommitAsync(IntegrationMessage message, CancellationToken token)
    {
        if (stage == "after-db") { Console.WriteLine("CRASH: business/Inbox committed; Kafka offset not committed. " + message.MessageId); Environment.Exit(78); }
        return Task.CompletedTask;
    }
}
