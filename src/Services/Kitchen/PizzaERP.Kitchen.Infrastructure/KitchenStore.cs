using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using PizzaERP.Kitchen.Domain;
using PizzaERP.Messaging.Kafka;

namespace PizzaERP.Kitchen.Infrastructure;

public sealed record KitchenActor(Guid TenantId, Guid ActorId, bool AllStores, IReadOnlySet<int> Stores);
public sealed record KitchenView(Guid OrderId, Guid StoreId, Guid ActorId, string State, long Version, DateTimeOffset ExpiresAt, JsonElement Lines)
{ public string? Fulfillment { get; init; } }
public sealed record KitchenStation(Guid StoreId, int StoreNumber, int Capacity, long Version, bool IsOpen);
public sealed record KitchenCapacity(int Capacity, long ExpectedVersion);
public sealed class KitchenFault(int status, string code) : Exception(code) { public int Status { get; } = status; }

public sealed class KitchenStore(MessageStore messages, int defaultCapacity = 10) : IMessageHandler
{
    public static readonly string[] Commands = ["RequestKitchenAcceptance.v1", "StartKitchenPreparation.v1", "CancelKitchenAcceptance.v1"];
    public static readonly string[] StoreFacts = ["StoreUpdated.v1", "StoreOpened.v1", "StoreClosed.v1"];
    public static void RequireDatabase(string connection, string expected)
    {
        if (new SqlConnectionStringBuilder(connection).InitialCatalog != expected || !expected.StartsWith("PizzaERP_Kitchen", StringComparison.Ordinal))
            throw new InvalidOperationException("Explicit separate PizzaERP_Kitchen database required.");
    }
    public static async Task InitializeAsync(string connection, string expected, CancellationToken token = default)
    {
        RequireDatabase(connection, expected); await new MessageStore(connection).InitializeAsync(token);
        await using var c = new SqlConnection(connection); await c.OpenAsync(token);
        await using var cmd = new SqlCommand("""
            IF SCHEMA_ID('Kitchen') IS NULL EXEC('CREATE SCHEMA Kitchen');
            IF OBJECT_ID('Kitchen.Stations') IS NULL CREATE TABLE Kitchen.Stations(
              TenantId uniqueidentifier NOT NULL,StoreId uniqueidentifier NOT NULL,StoreNumber int NOT NULL,
              IsOpen bit NOT NULL,SourceVersion bigint NOT NULL,Capacity int NOT NULL CHECK(Capacity BETWEEN 1 AND 500),
              CapacityVersion bigint NOT NULL,PRIMARY KEY(TenantId,StoreId),UNIQUE(TenantId,StoreNumber));
            IF OBJECT_ID('Kitchen.Tickets') IS NULL CREATE TABLE Kitchen.Tickets(
              TenantId uniqueidentifier NOT NULL,OrderId uniqueidentifier NOT NULL,StoreId uniqueidentifier NOT NULL,
              ActorId uniqueidentifier NOT NULL,State varchar(32) NOT NULL,Version bigint NOT NULL,
              ExpiresAt datetimeoffset NOT NULL,Lines nvarchar(max) NOT NULL CHECK(ISJSON(Lines)=1),
              Confirmed bit NOT NULL,StartEnvelope nvarchar(max) NULL,Fulfillment varchar(20) NULL,PRIMARY KEY(TenantId,OrderId));
            IF COL_LENGTH('Kitchen.Tickets','CreatedAt') IS NULL ALTER TABLE Kitchen.Tickets ADD CreatedAt datetimeoffset NOT NULL CONSTRAINT DF_KitchenCreatedAt DEFAULT SYSUTCDATETIME();
            IF COL_LENGTH('Kitchen.Tickets','ConfirmedVersion') IS NULL ALTER TABLE Kitchen.Tickets ADD ConfirmedVersion bigint NULL;
            IF OBJECT_ID('Kitchen.Commands') IS NULL CREATE TABLE Kitchen.Commands(
              TenantId uniqueidentifier NOT NULL,CommandId uniqueidentifier NOT NULL,Fingerprint char(64) NOT NULL,
              PRIMARY KEY(TenantId,CommandId));
            IF OBJECT_ID('Kitchen.Transitions') IS NULL CREATE TABLE Kitchen.Transitions(
              TenantId uniqueidentifier NOT NULL,OrderId uniqueidentifier NOT NULL,Version bigint NOT NULL,
              State varchar(32) NOT NULL,ActorId uniqueidentifier NULL,MessageId uniqueidentifier NULL,
              AtUtc datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),PRIMARY KEY(TenantId,OrderId,Version));
            IF OBJECT_ID('Kitchen.SchemaVersions') IS NULL CREATE TABLE Kitchen.SchemaVersions(Version int PRIMARY KEY);
            IF OBJECT_ID('Kitchen.CapacityChanges') IS NULL CREATE TABLE Kitchen.CapacityChanges(
              TenantId uniqueidentifier NOT NULL,StoreId uniqueidentifier NOT NULL,Version bigint NOT NULL,
              Capacity int NOT NULL,ActorId uniqueidentifier NOT NULL,AtUtc datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),
              PRIMARY KEY(TenantId,StoreId,Version));
            IF NOT EXISTS(SELECT 1 FROM Kitchen.SchemaVersions WHERE Version=1) INSERT Kitchen.SchemaVersions VALUES(1);
            IF COL_LENGTH('Kitchen.Tickets','Fulfillment') IS NULL ALTER TABLE Kitchen.Tickets ADD Fulfillment varchar(20) NULL;
            IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('Kitchen.Tickets') AND name='IX_KitchenStoreState')
              CREATE INDEX IX_KitchenStoreState ON Kitchen.Tickets(TenantId,StoreId,State) INCLUDE(ExpiresAt);
            IF DATABASE_PRINCIPAL_ID('pizza_kitchen_runtime') IS NULL CREATE ROLE pizza_kitchen_runtime;
            GRANT SELECT,INSERT,UPDATE ON Kitchen.Tickets TO pizza_kitchen_runtime;
            GRANT SELECT,INSERT,UPDATE ON Kitchen.Stations TO pizza_kitchen_runtime;
            GRANT SELECT,INSERT ON Kitchen.Commands TO pizza_kitchen_runtime;
            GRANT SELECT,INSERT ON Kitchen.Transitions TO pizza_kitchen_runtime;
            DENY UPDATE,DELETE ON Kitchen.Transitions TO pizza_kitchen_runtime;
            GRANT SELECT,INSERT ON Kitchen.CapacityChanges TO pizza_kitchen_runtime;
            DENY UPDATE,DELETE ON Kitchen.CapacityChanges TO pizza_kitchen_runtime;
            GRANT SELECT ON Kitchen.SchemaVersions TO pizza_kitchen_runtime;
            GRANT SELECT,INSERT ON Messaging.Inbox TO pizza_kitchen_runtime;
            GRANT SELECT,INSERT,UPDATE ON Messaging.Outbox TO pizza_kitchen_runtime;
            GRANT SELECT,INSERT,UPDATE ON Messaging.Quarantine TO pizza_kitchen_runtime;
            """, c); await cmd.ExecuteNonQueryAsync(token);
    }

    public async Task HandleAsync(SqlConnection c, SqlTransaction tx, IntegrationMessage m, CancellationToken token)
    {
        if (StoreFacts.Contains(m.Type)) { await ProjectStore(c, tx, m, token); return; }
        var p = m.Payload; var order = p.GetProperty("orderId").GetGuid(); var store = p.GetProperty("storeId").GetGuid();
        var actorId = p.GetProperty("actorId").GetGuid();
        var fulfillment = p.TryGetProperty("fulfillment", out var mode) ? mode.GetString() : null;
        if (fulfillment is not (null or "carryout" or "dinein" or "delivery")) throw new InvalidDataException("Invalid fulfillment.");
        if (order != m.AggregateId || store == Guid.Empty || actorId == Guid.Empty) throw new InvalidDataException("Kitchen identity mismatch.");
        await Gate(c, tx, m.TenantId, store, token);
        var old = await Read(c, tx, m.TenantId, order, token);
        if (old is not null && (old.StoreId != store || old.ActorId != actorId)) throw new InvalidDataException("Kitchen snapshot mismatch.");
        if (old is not null && old.Lines.GetArrayLength() > 0
            && !LineKeys(old.Lines).SequenceEqual(LineKeys(p.GetProperty("lines"))))
            throw new InvalidDataException("Kitchen recipe/quantity snapshot mismatch.");
        if (m.Type is "OrderCompleted" or "OrderCancelled" or "OrderOutForDelivery" or "OrderReady") return;
        if (m.Type == "OrderConfirmed")
        {
            if (old is null) throw new InvalidOperationException("Kitchen acceptance has not been projected.");
            if (old.State != "Accepted") return;
            await using (var proof = Cmd(c, tx, "IF EXISTS(SELECT 1 FROM Kitchen.Tickets WHERE TenantId=@t AND OrderId=@o AND ConfirmedVersion IS NOT NULL AND ConfirmedVersion<>@v) THROW 51000,'Conflicting Kitchen confirmation version',1; UPDATE Kitchen.Tickets SET Confirmed=1,ConfirmedVersion=@v WHERE TenantId=@t AND OrderId=@o", ("@t", m.TenantId), ("@o", order), ("@v", m.AggregateVersion))) await proof.ExecuteNonQueryAsync(token);
            await TryStart(c, tx, m.TenantId, order, token); return;
        }
        if (!Commands.Contains(m.Type)) throw new InvalidDataException("Unsupported kitchen command.");
        var command = p.GetProperty("commandId").GetGuid();
        if (command == Guid.Empty) throw new InvalidDataException("Command required.");
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(m.Type + p.GetRawText())));
        await using (var check = Cmd(c, tx, "SELECT Fingerprint FROM Kitchen.Commands WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND CommandId=@id", ("@t", m.TenantId), ("@id", command)))
        {
            if (await check.ExecuteScalarAsync(token) is string saved)
            { if (saved != fingerprint) throw new InvalidDataException("Conflicting kitchen command."); return; }
        }
        if (m.Type == "RequestKitchenAcceptance.v1")
        {
            if (old is null)
            {
                var lines = p.GetProperty("lines"); var expiry = p.GetProperty("expiresAt").GetDateTimeOffset();
                var actor = p.GetProperty("actorId").GetGuid();
                if (actor == Guid.Empty || lines.ValueKind != JsonValueKind.Array || lines.GetArrayLength() is < 1 or > 100)
                    throw new InvalidDataException("Kitchen snapshot required.");
                foreach (var line in lines.EnumerateArray())
                    if (line.GetProperty("variantId").GetInt32() < 1 || line.GetProperty("quantity").GetInt32() is < 1 or > 100)
                        throw new InvalidDataException("Invalid kitchen line.");
                var keys = LineKeys(lines);
                if (keys.Any(l => l.Recipe == Guid.Empty) || keys.Select(l => l.Variant).Distinct().Count() != keys.Length)
                    throw new InvalidDataException("Distinct published recipe variants required.");
                var accept = false;
                await using (var station = Cmd(c, tx, "SELECT Capacity-(SELECT COUNT(*) FROM Kitchen.Tickets WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND StoreId=@s AND State IN('Accepted','Preparing')) FROM Kitchen.Stations WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND StoreId=@s AND IsOpen=1", ("@t", m.TenantId), ("@s", store)))
                    accept = await station.ExecuteScalarAsync(token) is int available && available > 0 && expiry > await Now(c, tx, token);
                var state = accept ? "Accepted" : "Rejected";
                await using var insert = Cmd(c, tx, "INSERT Kitchen.Tickets(TenantId,OrderId,StoreId,ActorId,State,Version,ExpiresAt,Lines,Confirmed,Fulfillment) VALUES(@t,@o,@s,@a,@state,1,@e,@lines,0,@mode)",
                    ("@t", m.TenantId), ("@o", order), ("@s", store), ("@a", actor), ("@state", state), ("@e", expiry), ("@lines", lines.GetRawText()), ("@mode", (object?)fulfillment ?? DBNull.Value));
                await insert.ExecuteNonQueryAsync(token);
                await Audit(c, tx, m.TenantId, order, 1, state, null, m.MessageId, token);
                old = (await Read(c, tx, m.TenantId, order, token))!;
            }
            await Emit(c, tx, m, old, old.State == "Accepted" ? "KitchenAccepted" : "KitchenRejected", token);
        }
        else if (m.Type == "CancelKitchenAcceptance.v1")
        {
            if (old is null)
            {
                await using var insert = Cmd(c, tx, "INSERT Kitchen.Tickets(TenantId,OrderId,StoreId,ActorId,State,Version,ExpiresAt,Lines,Confirmed) VALUES(@t,@o,@s,@a,'Cancelled',1,@e,'[]',0)",
                    ("@t", m.TenantId), ("@o", order), ("@s", store), ("@a", p.GetProperty("actorId").GetGuid()), ("@e", p.GetProperty("expiresAt").GetDateTimeOffset()));
                await insert.ExecuteNonQueryAsync(token);
                await Audit(c, tx, m.TenantId, order, 1, "Cancelled", null, m.MessageId, token);
                old = (await Read(c, tx, m.TenantId, order, token))!;
            }
            else if (old.State == "Accepted") old = await Change(c, tx, m.TenantId, old, "Cancelled", null, m.MessageId, token);
            await Emit(c, tx, m, old, old.State is "Cancelled" or "Rejected" or "Expired" ? "KitchenCancelled" : "KitchenCancelRejected", token);
        }
        else
        {
            if (old is null) throw new InvalidOperationException("Kitchen acceptance missing.");
            if (old.State != "Accepted")
            {
                if (old.State != "Preparing") await Emit(c, tx, m, old, "KitchenStartRejected", token);
            }
            else
            {
                await using var intent = Cmd(c, tx, "UPDATE Kitchen.Tickets SET StartEnvelope=@j WHERE TenantId=@t AND OrderId=@o AND StartEnvelope IS NULL",
                    ("@j", JsonSerializer.Serialize(m, IntegrationMessage.Json)), ("@t", m.TenantId), ("@o", order));
                await intent.ExecuteNonQueryAsync(token);
                await TryStart(c, tx, m.TenantId, order, token);
            }
        }
        await using var seen = Cmd(c, tx, "INSERT Kitchen.Commands VALUES(@t,@id,@f)", ("@t", m.TenantId), ("@id", command), ("@f", fingerprint)); await seen.ExecuteNonQueryAsync(token);
    }

    public async Task<IReadOnlyList<KitchenView>> ListAsync(KitchenActor actor, Guid store, CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token); await Demand(c, null, actor, store, token);
        await using var cmd = Cmd(c, null, "SELECT TOP(100) OrderId FROM Kitchen.Tickets WHERE TenantId=@t AND StoreId=@s AND State IN('Accepted','Preparing','Ready') ORDER BY ExpiresAt", ("@t", actor.TenantId), ("@s", store));
        var ids = new List<Guid>(); await using (var r = await cmd.ExecuteReaderAsync(token)) while (await r.ReadAsync(token)) ids.Add(r.GetGuid(0));
        var result = new List<KitchenView>(); foreach (var id in ids) if (await Read(c, null, actor.TenantId, id, token) is { } item) result.Add(item);
        return result;
    }
    public async Task<KitchenView?> FindAsync(KitchenActor actor, Guid store, Guid order, CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token); await Demand(c, null, actor, store, token);
        var value = await Read(c, null, actor.TenantId, order, token); return value?.StoreId == store ? value : null;
    }
    public async Task<KitchenStation> StationAsync(KitchenActor actor, Guid store, CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token); await Demand(c, null, actor, store, token);
        await using var cmd = Cmd(c, null, "SELECT Capacity,CapacityVersion,IsOpen,StoreNumber FROM Kitchen.Stations WHERE TenantId=@t AND StoreId=@s", ("@t", actor.TenantId), ("@s", store));
        await using var r = await cmd.ExecuteReaderAsync(token); await r.ReadAsync(token);
        return new(store, r.GetInt32(3), r.GetInt32(0), r.GetInt64(1), r.GetBoolean(2));
    }
    public async Task<IReadOnlyList<KitchenStation>> StationsAsync(KitchenActor actor, CancellationToken token)
    {
        if (actor.TenantId == Guid.Empty || actor.ActorId == Guid.Empty) throw new KitchenFault(403, "kitchen_actor_required");
        await using var c = await messages.OpenAsync(token);
        await using var cmd = Cmd(c, null, "SELECT TOP(100) StoreId,StoreNumber,Capacity,CapacityVersion,IsOpen FROM Kitchen.Stations WHERE TenantId=@t AND (@all=1 OR StoreNumber IN(SELECT CONVERT(int,value) FROM OPENJSON(@numbers))) ORDER BY StoreNumber",
            ("@t", actor.TenantId), ("@all", actor.AllStores), ("@numbers", JsonSerializer.Serialize(actor.Stores)));
        var result = new List<KitchenStation>(); await using var r = await cmd.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token)) result.Add(new(r.GetGuid(0), r.GetInt32(1), r.GetInt32(2), r.GetInt64(3), r.GetBoolean(4)));
        return result;
    }
    public async Task<KitchenView> AdvanceAsync(KitchenActor actor, Guid store, Guid order, long expected, bool handOver, CancellationToken token)
    {
        if (expected < 1) throw new KitchenFault(400, "expected_version_required");
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        await Gate(c, tx, actor.TenantId, store, token); await Demand(c, tx, actor, store, token);
        var old = await Read(c, tx, actor.TenantId, order, token) ?? throw new KitchenFault(404, "ticket_not_found");
        if (old.StoreId != store) throw new KitchenFault(404, "ticket_not_found");
        var wanted = handOver ? "HandedOver" : "Ready";
        if (old.State == wanted) { await tx.CommitAsync(token); return old; }
        if (old.Version != expected) throw new KitchenFault(412, "kitchen_version_conflict");
        var domain = KitchenTicket.Restore(order, Enum.Parse<TicketState>(old.State));
        try { if (handOver) domain.HandOver(); else domain.Ready(); }
        catch (InvalidOperationException) { throw new KitchenFault(409, "kitchen_transition_conflict"); }
        var next = await Change(c, tx, actor.TenantId, old, domain.State.ToString(), actor.ActorId, null, token);
        await MessageStore.EnqueueAsync(c, tx, "pizza.kitchen.events.v1", IntegrationMessage.Create(handOver ? "HandedOver" : "KitchenReady",
            actor.TenantId, order, next.Version, new { storeId = store }, order), token);
        await tx.CommitAsync(token); return next;
    }
    public async Task SetCapacityAsync(KitchenActor actor, Guid store, KitchenCapacity input, CancellationToken token)
    {
        if (input.Capacity is < 1 or > 500 || input.ExpectedVersion < 1) throw new KitchenFault(400, "invalid_kitchen_capacity");
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        await Gate(c, tx, actor.TenantId, store, token); await Demand(c, tx, actor, store, token);
        await using var cmd = Cmd(c, tx, "UPDATE Kitchen.Stations SET Capacity=@capacity,CapacityVersion=CapacityVersion+1 WHERE TenantId=@t AND StoreId=@s AND CapacityVersion=@v",
            ("@capacity", input.Capacity), ("@t", actor.TenantId), ("@s", store), ("@v", input.ExpectedVersion));
        if (await cmd.ExecuteNonQueryAsync(token) != 1) throw new KitchenFault(412, "capacity_version_conflict");
        await using var audit = Cmd(c, tx, "INSERT Kitchen.CapacityChanges(TenantId,StoreId,Version,Capacity,ActorId) VALUES(@t,@s,@v,@capacity,@a)",
            ("@t", actor.TenantId), ("@s", store), ("@v", input.ExpectedVersion + 1), ("@capacity", input.Capacity), ("@a", actor.ActorId));
        await audit.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
    }
    public async Task<bool> ExpireOneAsync(CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token);
        Guid tenant, store, order;
        await using (var candidate = Cmd(c, null, "SELECT TOP(1) TenantId,StoreId,OrderId FROM Kitchen.Tickets WHERE State='Accepted' AND Confirmed=0 AND ExpiresAt<=SYSUTCDATETIME() ORDER BY ExpiresAt"))
        {
            await using var r = await candidate.ExecuteReaderAsync(token); if (!await r.ReadAsync(token)) return false;
            tenant = r.GetGuid(0); store = r.GetGuid(1); order = r.GetGuid(2);
        }
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token); await Gate(c, tx, tenant, store, token);
        var old = (await Read(c, tx, tenant, order, token))!;
        await using var check = Cmd(c, tx, "SELECT Confirmed FROM Kitchen.Tickets WHERE TenantId=@t AND OrderId=@o", ("@t", tenant), ("@o", order));
        if (old.State == "Accepted" && old.ExpiresAt <= await Now(c, tx, token) && !(bool)(await check.ExecuteScalarAsync(token))!)
        {
            var next = await Change(c, tx, tenant, old, "Expired", null, null, token);
            await MessageStore.EnqueueAsync(c, tx, "pizza.kitchen.events.v1", IntegrationMessage.Create("KitchenExpired", tenant, order,
                next.Version, new { storeId = store }, order), token);
        }
        await tx.CommitAsync(token); return true;
    }

    public async Task<(long Pending, long Active, long OldestSeconds, long Rejected, long Expired)> MetricsAsync(CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token);
        await using var cmd = Cmd(c, null, "SELECT COUNT_BIG(CASE WHEN State='Accepted' THEN 1 END),COUNT_BIG(CASE WHEN State IN('Accepted','Preparing','Ready') THEN 1 END),COALESCE(DATEDIFF_BIG(second,MIN(CASE WHEN State IN('Accepted','Preparing','Ready') THEN CreatedAt END),SYSUTCDATETIME()),0),COUNT_BIG(CASE WHEN State='Rejected' THEN 1 END),COUNT_BIG(CASE WHEN State='Expired' THEN 1 END) FROM Kitchen.Tickets");
        await using var r = await cmd.ExecuteReaderAsync(token); await r.ReadAsync(token);
        return (r.GetInt64(0), r.GetInt64(1), Math.Max(0, r.GetInt64(2)), r.GetInt64(3), r.GetInt64(4));
    }

    private static async Task TryStart(SqlConnection c, SqlTransaction tx, Guid tenant, Guid order, CancellationToken token)
    {
        var old = (await Read(c, tx, tenant, order, token))!;
        if (old.State != "Accepted") return;
        await using var cmd = Cmd(c, tx, "SELECT StartEnvelope FROM Kitchen.Tickets WHERE TenantId=@t AND OrderId=@o AND Confirmed=1 AND ConfirmedVersion=TRY_CONVERT(bigint,JSON_VALUE(StartEnvelope,'$.aggregateVersion'))", ("@t", tenant), ("@o", order));
        if (await cmd.ExecuteScalarAsync(token) is not string json) return;
        var start = JsonSerializer.Deserialize<IntegrationMessage>(json, IntegrationMessage.Json)!;
        var domain = KitchenTicket.Restore(order, TicketState.Accepted); domain.Start(true);
        var next = await Change(c, tx, tenant, old, domain.State.ToString(), null, start.MessageId, token);
        await Emit(c, tx, start, next, "KitchenStarted", token);
    }
    private async Task ProjectStore(SqlConnection c, SqlTransaction tx, IntegrationMessage m, CancellationToken token)
    {
        if (defaultCapacity is < 1 or > 500) throw new InvalidOperationException("Default capacity must be 1–500.");
        var s = m.Payload.GetProperty("store"); var id = s.GetProperty("id").GetGuid(); var number = s.GetProperty("storeNumber").GetInt32();
        if (id != m.AggregateId || s.GetProperty("tenantId").GetGuid() != m.TenantId || s.GetProperty("version").GetInt64() != m.AggregateVersion || number < 1)
            throw new InvalidDataException("Store envelope mismatch.");
        await Gate(c, tx, m.TenantId, id, token);
        await using var cmd = Cmd(c, tx, "IF EXISTS(SELECT 1 FROM Kitchen.Stations WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND StoreId=@s AND SourceVersion=@v AND (StoreNumber<>@n OR IsOpen<>@open)) THROW 51000,'Conflicting Kitchen store scope',1; IF NOT EXISTS(SELECT 1 FROM Kitchen.Stations WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND StoreId=@s) INSERT Kitchen.Stations VALUES(@t,@s,@n,@open,@v,@capacity,1); ELSE UPDATE Kitchen.Stations SET StoreNumber=@n,IsOpen=@open,SourceVersion=@v WHERE TenantId=@t AND StoreId=@s AND SourceVersion<@v;",
            ("@t", m.TenantId), ("@s", id), ("@n", number), ("@open", s.GetProperty("isOpen").GetBoolean()), ("@v", m.AggregateVersion), ("@capacity", defaultCapacity)); await cmd.ExecuteNonQueryAsync(token);
    }
    private static async Task<KitchenView> Change(SqlConnection c, SqlTransaction tx, Guid tenant, KitchenView old, string state, Guid? actor, Guid? message, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, "UPDATE Kitchen.Tickets SET State=@state,Version=Version+1 WHERE TenantId=@t AND OrderId=@o AND Version=@v", ("@state", state), ("@t", tenant), ("@o", old.OrderId), ("@v", old.Version));
        if (await cmd.ExecuteNonQueryAsync(token) != 1) throw new InvalidOperationException("Kitchen version conflict.");
        await Audit(c, tx, tenant, old.OrderId, old.Version + 1, state, actor, message, token);
        return old with { State = state, Version = old.Version + 1 };
    }
    private static async Task Audit(SqlConnection c, SqlTransaction tx, Guid tenant, Guid order, long version, string state, Guid? actor, Guid? message, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, "INSERT Kitchen.Transitions(TenantId,OrderId,Version,State,ActorId,MessageId) VALUES(@t,@o,@v,@state,@a,@m)",
            ("@t", tenant), ("@o", order), ("@v", version), ("@state", state), ("@a", (object?)actor ?? DBNull.Value), ("@m", (object?)message ?? DBNull.Value)); await cmd.ExecuteNonQueryAsync(token);
    }
    private static Task Emit(SqlConnection c, SqlTransaction tx, IntegrationMessage source, KitchenView view, string type, CancellationToken token)
        => MessageStore.EnqueueAsync(c, tx, "pizza.kitchen.events.v1", IntegrationMessage.Create(type, source.TenantId, view.OrderId, view.Version,
            new { storeId = view.StoreId }, source.CorrelationId, source.MessageId), token);
    private static async Task<KitchenView?> Read(SqlConnection c, SqlTransaction? tx, Guid tenant, Guid order, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, "SELECT StoreId,State,Version,ExpiresAt,Lines,ActorId,Fulfillment FROM Kitchen.Tickets WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND OrderId=@o", ("@t", tenant), ("@o", order));
        await using var r = await cmd.ExecuteReaderAsync(token); if (!await r.ReadAsync(token)) return null;
        return new(order, r.GetGuid(0), r.GetGuid(5), r.GetString(1), r.GetInt64(2), r.GetDateTimeOffset(3), JsonSerializer.Deserialize<JsonElement>(r.GetString(4))) { Fulfillment = r.IsDBNull(6) ? null : r.GetString(6) };
    }
    private static async Task Demand(SqlConnection c, SqlTransaction? tx, KitchenActor actor, Guid store, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, "SELECT StoreNumber FROM Kitchen.Stations WITH(HOLDLOCK) WHERE TenantId=@t AND StoreId=@s", ("@t", actor.TenantId), ("@s", store));
        if (actor.ActorId == Guid.Empty || actor.TenantId == Guid.Empty || await cmd.ExecuteScalarAsync(token) is not int number
            || !actor.AllStores && !actor.Stores.Contains(number)) throw new KitchenFault(404, "kitchen_store_not_found");
    }
    private static async Task Gate(SqlConnection c, SqlTransaction tx, Guid tenant, Guid store, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, "DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r;", ("@key", $"kitchen:{tenant:N}:{store:N}"));
        if (Convert.ToInt32(await cmd.ExecuteScalarAsync(token)) < 0) throw new KitchenFault(503, "kitchen_busy");
    }
    private static async Task<DateTimeOffset> Now(SqlConnection c, SqlTransaction tx, CancellationToken token)
    { await using var cmd = Cmd(c, tx, "SELECT TODATETIMEOFFSET(SYSUTCDATETIME(),'+00:00')"); return (DateTimeOffset)(await cmd.ExecuteScalarAsync(token))!; }
    private static (int Variant, Guid Recipe, int Quantity)[] LineKeys(JsonElement lines) => lines.EnumerateArray()
        .Select(l => (Variant: l.GetProperty("variantId").GetInt32(), Recipe: l.GetProperty("recipeVersion").GetGuid(), Quantity: l.GetProperty("quantity").GetInt32()))
        .OrderBy(l => l.Variant).ThenBy(l => l.Recipe).ToArray();
    private static SqlCommand Cmd(SqlConnection c, SqlTransaction? tx, string sql, params (string Name, object Value)[] values)
    { var cmd = new SqlCommand(sql, c, tx); foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value); return cmd; }
}
