using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using PizzaERP.Messaging.Kafka;

namespace PizzaERP.Payment.Infrastructure;

public sealed record CodActor(Guid TenantId, Guid ActorId, bool AllStores, IReadOnlySet<int> Stores);
public sealed record CodReceipt(Guid ReceiptId, long ExpectedVersion);
public sealed record CodCashRefund(Guid ReceiptId, long ExpectedVersion, string Reason);
public sealed record CodView(Guid OrderId, Guid StoreId, Guid ActorId, Guid AttemptId, decimal Amount, string Currency,
    string Status, long Version, Guid? ReceiptId, Guid? RefundReceiptId);
public sealed class CodFault(int status, string code) : Exception(code) { public int Status { get; } = status; }

public sealed class CodPaymentStore(MessageStore messages) : IMessageHandler
{
    public static readonly string[] Commands = ["RegisterCodPayment.v1", "CancelCodPayment.v1"];
    public static readonly string[] OrderFacts = ["OrderConfirmed", "OrderCompleted", "OrderCancelled", "OrderOutForDelivery", "OrderReady"];
    public static readonly string[] StoreFacts = ["StoreUpdated.v1", "StoreOpened.v1", "StoreClosed.v1"];

    public static void RequireDatabase(string connection, string expected)
    {
        var name = new SqlConnectionStringBuilder(connection).InitialCatalog;
        if (name != expected || !name.StartsWith("PizzaERP_Payment", StringComparison.Ordinal))
            throw new InvalidOperationException("Explicit separate PizzaERP_Payment database required.");
    }
    public static async Task InitializeAsync(string connection, string expected, CancellationToken token = default)
    {
        RequireDatabase(connection, expected);
        await new MessageStore(connection).InitializeAsync(token);
        await using var c = new SqlConnection(connection); await c.OpenAsync(token);
        await using var cmd = new SqlCommand("""
            IF SCHEMA_ID('Payment') IS NULL EXEC('CREATE SCHEMA Payment');
            IF OBJECT_ID('Payment.CodReceivables') IS NULL CREATE TABLE Payment.CodReceivables(
              TenantId uniqueidentifier NOT NULL, OrderId uniqueidentifier NOT NULL, StoreId uniqueidentifier NOT NULL,
              ActorId uniqueidentifier NOT NULL, AttemptId uniqueidentifier NOT NULL,
              Amount decimal(18,0) NOT NULL CHECK(Amount>0), Currency char(3) NOT NULL CHECK(Currency='VND'),
              Status varchar(32) NOT NULL, Version bigint NOT NULL, OrderVersion bigint NOT NULL,
              ReceiptId uniqueidentifier NULL, CollectorId uniqueidentifier NULL, RefundReceiptId uniqueidentifier NULL,
              PRIMARY KEY(TenantId,OrderId));
            IF OBJECT_ID('Payment.CodCommands') IS NULL CREATE TABLE Payment.CodCommands(
              TenantId uniqueidentifier NOT NULL, CommandId uniqueidentifier NOT NULL, Fingerprint char(64) NOT NULL,
              PRIMARY KEY(TenantId,CommandId));
            IF OBJECT_ID('Payment.CodLedger') IS NULL CREATE TABLE Payment.CodLedger(
              Id bigint IDENTITY PRIMARY KEY, TenantId uniqueidentifier NOT NULL, OrderId uniqueidentifier NOT NULL,
              Kind varchar(32) NOT NULL, Amount decimal(18,0) NOT NULL, ActorId uniqueidentifier NULL,
              ReferenceId uniqueidentifier NOT NULL, OccurredAt datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(), Reason nvarchar(256) NULL,
              UNIQUE(TenantId,ReferenceId,Kind));
            IF OBJECT_ID('Payment.CodStoreScopes') IS NULL CREATE TABLE Payment.CodStoreScopes(
              TenantId uniqueidentifier NOT NULL, StoreId uniqueidentifier NOT NULL, StoreNumber int NOT NULL,
              Version bigint NOT NULL, PRIMARY KEY(TenantId,StoreId));
            IF OBJECT_ID('Payment.CodSchemaVersions') IS NULL CREATE TABLE Payment.CodSchemaVersions(Version int PRIMARY KEY);
            IF COL_LENGTH('Payment.CodReceivables','RefundReceiptId') IS NULL ALTER TABLE Payment.CodReceivables ADD RefundReceiptId uniqueidentifier NULL;
            IF COL_LENGTH('Payment.CodLedger','Reason') IS NULL ALTER TABLE Payment.CodLedger ADD Reason nvarchar(256) NULL;
            IF NOT EXISTS(SELECT 1 FROM Payment.CodSchemaVersions WHERE Version=1) INSERT Payment.CodSchemaVersions VALUES(1);
            IF DATABASE_PRINCIPAL_ID('pizza_payment_cod_runtime') IS NULL CREATE ROLE pizza_payment_cod_runtime;
            GRANT SELECT,INSERT,UPDATE ON Payment.CodReceivables TO pizza_payment_cod_runtime;
            GRANT SELECT,INSERT ON Payment.CodCommands TO pizza_payment_cod_runtime;
            GRANT SELECT,INSERT ON Payment.CodLedger TO pizza_payment_cod_runtime;
            DENY UPDATE,DELETE ON Payment.CodLedger TO pizza_payment_cod_runtime;
            GRANT SELECT,INSERT,UPDATE ON Payment.CodStoreScopes TO pizza_payment_cod_runtime;
            GRANT SELECT ON Payment.CodSchemaVersions TO pizza_payment_cod_runtime;
            GRANT SELECT,INSERT ON Messaging.Inbox TO pizza_payment_cod_runtime;
            GRANT SELECT,INSERT,UPDATE ON Messaging.Outbox TO pizza_payment_cod_runtime;
            GRANT SELECT,INSERT,UPDATE ON Messaging.Quarantine TO pizza_payment_cod_runtime;
            """, c);
        await cmd.ExecuteNonQueryAsync(token);
    }

    public async Task HandleAsync(SqlConnection c, SqlTransaction tx, IntegrationMessage message, CancellationToken token)
    {
        if (StoreFacts.Contains(message.Type)) { await ProjectStore(c, tx, message, token); return; }
        var p = message.Payload;
        var order = p.GetProperty("orderId").GetGuid(); var store = p.GetProperty("storeId").GetGuid();
        var actor = p.GetProperty("actorId").GetGuid(); var attempt = p.GetProperty("attemptId").GetGuid();
        var amount = p.GetProperty("amount").GetDecimal(); var currency = p.GetProperty("currency").GetString();
        if (order != message.AggregateId || new[] { order, store, actor, attempt }.Any(x => x == Guid.Empty)
            || amount <= 0 || amount > 999999999999999999m || decimal.Truncate(amount) != amount || currency != "VND")
            throw new InvalidDataException("Invalid COD snapshot.");
        await Gate(c, tx, message.TenantId, order, token);
        var old = await Read(c, tx, message.TenantId, order, token);
        if (old is not null && (old.StoreId != store || old.ActorId != actor || old.AttemptId != attempt || old.Amount != amount || old.Currency != currency))
            throw new InvalidDataException("COD snapshot conflict.");
        if (Commands.Contains(message.Type))
        {
            var command = p.GetProperty("commandId").GetGuid();
            if (command == Guid.Empty) throw new InvalidDataException("Command ID required.");
            var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(message.Type + p.GetRawText())));
            await using (var check = Cmd(c, tx, "SELECT Fingerprint FROM Payment.CodCommands WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND CommandId=@id", ("@t", message.TenantId), ("@id", command)))
            {
                if (await check.ExecuteScalarAsync(token) is string saved)
                { if (saved != fingerprint) throw new InvalidDataException("Conflicting COD command."); return; }
            }
            string result;
            if (old is null)
            {
                var cancelled = message.Type == "CancelCodPayment.v1";
                var expired = p.GetProperty("expiresAt").GetDateTimeOffset() <= await Now(c, tx, token);
                var state = cancelled || expired ? "Cancelled" : "Pending";
                await using var insert = Cmd(c, tx, "INSERT Payment.CodReceivables(TenantId,OrderId,StoreId,ActorId,AttemptId,Amount,Currency,Status,Version,OrderVersion) VALUES(@t,@o,@s,@a,@attempt,@amount,'VND',@state,1,0)",
                    ("@t", message.TenantId), ("@o", order), ("@s", store), ("@a", actor), ("@attempt", attempt), ("@amount", amount), ("@state", state));
                await insert.ExecuteNonQueryAsync(token);
                await Ledger(c, tx, message.TenantId, order, state == "Pending" ? "Registered" : "Cancelled", amount, null, command, token);
                result = cancelled ? "PaymentCodCancelled" : expired ? "PaymentCodRejected" : "PaymentCodRegistered";
            }
            else
            {
                await using var identity = Cmd(c, tx, "SELECT AttemptId FROM Payment.CodReceivables WHERE TenantId=@t AND OrderId=@o", ("@t", message.TenantId), ("@o", order));
                if ((Guid)(await identity.ExecuteScalarAsync(token))! != attempt) throw new InvalidDataException("Attempt mismatch.");
                if (message.Type == "RegisterCodPayment.v1") result = old.Status == "Cancelled" ? "PaymentCodRejected" : "PaymentCodRegistered";
                else if (old.Status is "Collected" or "Refunded" or "Confirmed" or "ReadyToCollect") result = "PaymentCodCancelRejected";
                else
                {
                    if (old.Status != "Cancelled")
                    {
                        await SetStatus(c, tx, message.TenantId, order, "Cancelled", token);
                        await Ledger(c, tx, message.TenantId, order, "Cancelled", amount, null, command, token);
                    }
                    result = "PaymentCodCancelled";
                }
            }
            var savedResult = (await Read(c, tx, message.TenantId, order, token))!;
            var reply = IntegrationMessage.Create(result, message.TenantId, order, savedResult.Version,
                new { storeId = store, attemptId = attempt, amount, currency = "VND" }, message.CorrelationId, message.MessageId);
            await MessageStore.EnqueueAsync(c, tx, "pizza.payment.events.v1", reply, token);
            await using var seen = Cmd(c, tx, "INSERT Payment.CodCommands VALUES(@t,@id,@f)", ("@t", message.TenantId), ("@id", command), ("@f", fingerprint));
            await seen.ExecuteNonQueryAsync(token); return;
        }
        if (!OrderFacts.Contains(message.Type)) throw new InvalidDataException("Unsupported COD fact.");
        if (message.Type is "OrderOutForDelivery" or "OrderReady") return;
        // Online orders share the Ordering topic; they never create a COD receivable.
        if (old is null)
        {
            if (message.Type == "OrderCancelled") return; // An early rejection may never request COD registration.
            if (p.TryGetProperty("cashOnDelivery", out var cod) && cod.GetBoolean()) throw new InvalidOperationException("COD registration not yet projected.");
            return;
        }
        await using var version = Cmd(c, tx, "SELECT OrderVersion FROM Payment.CodReceivables WHERE TenantId=@t AND OrderId=@o", ("@t", message.TenantId), ("@o", order));
        if (Convert.ToInt64(await version.ExecuteScalarAsync(token)) >= message.AggregateVersion) return;
        var next = message.Type switch { "OrderConfirmed" => "Confirmed", "OrderCompleted" => "ReadyToCollect", _ => "Cancelled" };
        if (old.Status is "Collected" or "Refunded" || old.Status == "Cancelled" && next != "Cancelled"
            || old.Status == "ReadyToCollect" && next == "Confirmed") throw new InvalidDataException("Order contradicts COD state.");
        await using var update = Cmd(c, tx, "UPDATE Payment.CodReceivables SET Status=@state,OrderVersion=@v,Version=Version+1 WHERE TenantId=@t AND OrderId=@o",
            ("@state", next), ("@v", message.AggregateVersion), ("@t", message.TenantId), ("@o", order));
        await update.ExecuteNonQueryAsync(token);
    }

    public async Task<CodView?> FindAsync(CodActor actor, Guid order, bool readAny, CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token);
        var value = await Read(c, null, actor.TenantId, order, token);
        if (value is null || !readAny && value.ActorId != actor.ActorId) return null;
        await Demand(c, null, actor, value.StoreId, token); return value;
    }
    public async Task<CodView> CollectAsync(CodActor actor, Guid order, CodReceipt input, CancellationToken token)
    {
        if (input.ReceiptId == Guid.Empty || input.ExpectedVersion < 1) throw new CodFault(400, "invalid_receipt");
        await using var c = await messages.OpenAsync(token);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        await Gate(c, tx, actor.TenantId, order, token);
        var value = await Read(c, tx, actor.TenantId, order, token) ?? throw new CodFault(404, "cod_not_found");
        await Demand(c, tx, actor, value.StoreId, token);
        if (value.Status is "Collected" or "Refunded")
        {
            if (value.ReceiptId != input.ReceiptId) throw new CodFault(409, "already_collected");
            await tx.CommitAsync(token); return value;
        }
        if (value.Status != "ReadyToCollect") throw new CodFault(409, "order_not_delivered");
        if (value.Version != input.ExpectedVersion) throw new CodFault(412, "cod_version_conflict");
        await Ledger(c, tx, actor.TenantId, order, "Collected", value.Amount, actor.ActorId, input.ReceiptId, token);
        await using var update = Cmd(c, tx, "UPDATE Payment.CodReceivables SET Status='Collected',Version=Version+1,ReceiptId=@r,CollectorId=@a WHERE TenantId=@t AND OrderId=@o",
            ("@r", input.ReceiptId), ("@a", actor.ActorId), ("@t", actor.TenantId), ("@o", order));
        await update.ExecuteNonQueryAsync(token);
        var fact = IntegrationMessage.Create("PaymentCodCollected", actor.TenantId, order, value.Version + 1,
            new { storeId = value.StoreId, attemptId = value.AttemptId, amount = value.Amount, currency = value.Currency, receiptId = input.ReceiptId });
        await MessageStore.EnqueueAsync(c, tx, "pizza.payment.events.v1", fact, token);
        var result = (await Read(c, tx, actor.TenantId, order, token))!;
        await tx.CommitAsync(token); return result;
    }

    // Records a cash return explicitly confirmed by an authorized operator; does not call any PSP.
    public async Task<CodView> RecordCashRefundAsync(CodActor actor, Guid order, CodCashRefund input, CancellationToken token)
    {
        if (input.ReceiptId == Guid.Empty || input.ExpectedVersion < 1 || string.IsNullOrWhiteSpace(input.Reason)
            || input.Reason.Trim().Length is < 3 or > 256) throw new CodFault(400, "invalid_cash_refund");
        await using var c = await messages.OpenAsync(token);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        await Gate(c, tx, actor.TenantId, order, token);
        var value = await Read(c, tx, actor.TenantId, order, token) ?? throw new CodFault(404, "cod_not_found");
        await Demand(c, tx, actor, value.StoreId, token);
        if (value.Status == "Refunded")
        {
            if (value.RefundReceiptId != input.ReceiptId) throw new CodFault(409, "already_refunded");
            await using var reason = Cmd(c, tx, "SELECT Reason FROM Payment.CodLedger WHERE TenantId=@t AND OrderId=@o AND ReferenceId=@r AND Kind='Refunded'",
                ("@t", actor.TenantId), ("@o", order), ("@r", input.ReceiptId));
            if ((string?)await reason.ExecuteScalarAsync(token) != input.Reason.Trim()) throw new CodFault(409, "refund_idempotency_conflict");
            await tx.CommitAsync(token); return value;
        }
        if (value.Status != "Collected") throw new CodFault(409, "cash_not_collected");
        if (value.Version != input.ExpectedVersion) throw new CodFault(412, "cod_version_conflict");
        await Ledger(c, tx, actor.TenantId, order, "Refunded", value.Amount, actor.ActorId, input.ReceiptId, token, input.Reason.Trim());
        await using var update = Cmd(c, tx, "UPDATE Payment.CodReceivables SET Status='Refunded',Version=Version+1,RefundReceiptId=@r WHERE TenantId=@t AND OrderId=@o",
            ("@r", input.ReceiptId), ("@t", actor.TenantId), ("@o", order));
        await update.ExecuteNonQueryAsync(token);
        await MessageStore.EnqueueAsync(c, tx, "pizza.payment.events.v1", IntegrationMessage.Create("PaymentCodRefunded", actor.TenantId, order,
            value.Version + 1, new { storeId = value.StoreId, actorId = value.ActorId, attemptId = value.AttemptId,
                amount = value.Amount, currency = value.Currency, receiptId = input.ReceiptId }, order), token);
        var result = (await Read(c, tx, actor.TenantId, order, token))!;
        await tx.CommitAsync(token); return result;
    }

    private static async Task ProjectStore(SqlConnection c, SqlTransaction tx, IntegrationMessage m, CancellationToken token)
    {
        var s = m.Payload.GetProperty("store"); var id = s.GetProperty("id").GetGuid();
        var tenant = s.GetProperty("tenantId").GetGuid(); var version = s.GetProperty("version").GetInt64();
        var number = s.GetProperty("storeNumber").GetInt32();
        if (id != m.AggregateId || tenant != m.TenantId || version != m.AggregateVersion || number < 1) throw new InvalidDataException("Store envelope mismatch.");
        await using var cmd = Cmd(c, tx, "IF EXISTS(SELECT 1 FROM Payment.CodStoreScopes WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND StoreId=@s AND Version=@v AND StoreNumber<>@n) THROW 51000,'Conflicting store scope',1; IF NOT EXISTS(SELECT 1 FROM Payment.CodStoreScopes WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND StoreId=@s) INSERT Payment.CodStoreScopes VALUES(@t,@s,@n,@v); ELSE UPDATE Payment.CodStoreScopes SET StoreNumber=@n,Version=@v WHERE TenantId=@t AND StoreId=@s AND Version<@v;",
            ("@t", tenant), ("@s", id), ("@n", number), ("@v", version)); await cmd.ExecuteNonQueryAsync(token);
    }
    private static async Task Demand(SqlConnection c, SqlTransaction? tx, CodActor actor, Guid store, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, "SELECT StoreNumber FROM Payment.CodStoreScopes WITH(HOLDLOCK) WHERE TenantId=@t AND StoreId=@s", ("@t", actor.TenantId), ("@s", store));
        if (actor.TenantId == Guid.Empty || actor.ActorId == Guid.Empty || await cmd.ExecuteScalarAsync(token) is not int n
            || !actor.AllStores && !actor.Stores.Contains(n)) throw new CodFault(404, "cod_not_found");
    }
    private static async Task<CodView?> Read(SqlConnection c, SqlTransaction? tx, Guid tenant, Guid order, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, "SELECT StoreId,ActorId,Amount,Currency,Status,Version,ReceiptId,AttemptId,RefundReceiptId FROM Payment.CodReceivables WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND OrderId=@o", ("@t", tenant), ("@o", order));
        await using var r = await cmd.ExecuteReaderAsync(token);
        return await r.ReadAsync(token) ? new(order, r.GetGuid(0), r.GetGuid(1), r.GetGuid(7), r.GetDecimal(2), r.GetString(3), r.GetString(4), r.GetInt64(5), r.IsDBNull(6) ? null : r.GetGuid(6), r.IsDBNull(8) ? null : r.GetGuid(8)) : null;
    }
    private static async Task Gate(SqlConnection c, SqlTransaction tx, Guid tenant, Guid order, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, "DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r;", ("@key", $"cod:{tenant:N}:{order:N}"));
        if (Convert.ToInt32(await cmd.ExecuteScalarAsync(token)) < 0) throw new CodFault(503, "cod_busy");
    }
    private static async Task SetStatus(SqlConnection c, SqlTransaction tx, Guid tenant, Guid order, string state, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, "UPDATE Payment.CodReceivables SET Status=@state,Version=Version+1 WHERE TenantId=@t AND OrderId=@o", ("@state", state), ("@t", tenant), ("@o", order)); await cmd.ExecuteNonQueryAsync(token);
    }
    private static async Task Ledger(SqlConnection c, SqlTransaction tx, Guid tenant, Guid order, string kind, decimal amount, Guid? actor, Guid reference, CancellationToken token, string? reason = null)
    {
        await using var cmd = Cmd(c, tx, "INSERT Payment.CodLedger(TenantId,OrderId,Kind,Amount,ActorId,ReferenceId,Reason) VALUES(@t,@o,@k,@amount,@a,@ref,@reason)",
            ("@t", tenant), ("@o", order), ("@k", kind), ("@amount", amount), ("@a", (object?)actor ?? DBNull.Value), ("@ref", reference), ("@reason", (object?)reason ?? DBNull.Value)); await cmd.ExecuteNonQueryAsync(token);
    }
    private static async Task<DateTimeOffset> Now(SqlConnection c, SqlTransaction tx, CancellationToken token)
    { await using var cmd = Cmd(c, tx, "SELECT TODATETIMEOFFSET(SYSUTCDATETIME(),'+00:00')"); return (DateTimeOffset)(await cmd.ExecuteScalarAsync(token))!; }
    private static SqlCommand Cmd(SqlConnection c, SqlTransaction? tx, string sql, params (string Name, object Value)[] values)
    { var cmd = new SqlCommand(sql, c, tx); foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value); return cmd; }
}
