using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Ordering.Domain;

namespace PizzaERP.Ordering.Infrastructure;

public sealed record CheckoutRequest(Guid QuoteId, Guid StoreId, string Fulfillment, string PaymentMethod, DeliveryDetails? Delivery = null, Guid? CustomerId = null, CheckoutPromotion? Promotion = null);
public sealed class CheckoutFault(int status, string code) : Exception(code)
{
    public int Status { get; } = status;
}

public sealed class CheckoutStore(MessageStore messages) : IMessageHandler
{
    public static readonly string[] Facts = ["InventoryReceived.v1", "InventoryReserved", "InventoryRejected", "InventoryCommitted",
        "InventoryReleased", "InventoryExpired", "KitchenAccepted", "KitchenRejected", "KitchenCancelled",
        "KitchenStarted", "KitchenReady", "HandedOver", "PaymentCaptured", "PaymentCapturedLate",
        "PaymentFailed", "PaymentUnknown", "RefundCompleted", "PaymentCodRegistered", "PaymentCodRejected",
        "PaymentCodCancelled", "PaymentCodCancelRejected", "PaymentCodCollected", "PaymentCodRefunded",
        "KitchenExpired", "KitchenStartRejected", "KitchenCancelRejected", "PaymentRefunded.v1",
        "PromotionReserved", "PromotionRejected", "PromotionConfirmed", "PromotionConfirmRejected", "PromotionReleased", "PromotionReleaseRejected", "PromotionExpired"];

    public static void RequireDatabase(string connection, string expected)
    {
        var name = new SqlConnectionStringBuilder(connection).InitialCatalog;
        if (name != expected || !name.StartsWith("PizzaERP_Ordering", StringComparison.Ordinal))
            throw new InvalidOperationException("Explicit separate PizzaERP_Ordering database required.");
    }

    public static async Task InitializeAsync(string connection, string expected, CancellationToken token = default)
    {
        RequireDatabase(connection, expected);
        await StoreProjection.InitializeAsync(connection, expected, token);
        await using var c = new SqlConnection(connection); await c.OpenAsync(token);
        await using var cmd = new SqlCommand("""
            IF OBJECT_ID('Ordering.Checkouts') IS NULL CREATE TABLE Ordering.Checkouts(
              TenantId uniqueidentifier NOT NULL, Id uniqueidentifier NOT NULL, ActorId uniqueidentifier NOT NULL,
              IdempotencyKey varchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL, Fingerprint char(64) NOT NULL,
              Deadline datetimeoffset NOT NULL, Version bigint NOT NULL, Active bit NOT NULL,
              Document nvarchar(max) NOT NULL CHECK(ISJSON(Document)=1),
              CONSTRAINT PK_OrderingCheckouts PRIMARY KEY(TenantId,Id),
              CONSTRAINT UQ_OrderingCheckoutKey UNIQUE(TenantId,ActorId,IdempotencyKey));
            IF OBJECT_ID('Ordering.CheckoutEffects') IS NULL CREATE TABLE Ordering.CheckoutEffects(
              TenantId uniqueidentifier NOT NULL, OrderId uniqueidentifier NOT NULL,
              Kind varchar(80) NOT NULL, MessageId uniqueidentifier NOT NULL,
              CONSTRAINT PK_OrderingCheckoutEffects PRIMARY KEY(TenantId,OrderId,Kind));
            IF OBJECT_ID('Ordering.AbandonedKeys') IS NULL CREATE TABLE Ordering.AbandonedKeys(
              TenantId uniqueidentifier NOT NULL,ActorId uniqueidentifier NOT NULL,
              IdempotencyKey varchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
              AtUtc datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),PRIMARY KEY(TenantId,ActorId,IdempotencyKey));
            IF OBJECT_ID('Ordering.CheckoutTransitions') IS NULL CREATE TABLE Ordering.CheckoutTransitions(
              TenantId uniqueidentifier NOT NULL, OrderId uniqueidentifier NOT NULL, Version bigint NOT NULL,
              FromPhase varchar(40) NOT NULL, ToPhase varchar(40) NOT NULL, FactMessageId uniqueidentifier NULL,
              OccurredAt datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),
              CONSTRAINT PK_OrderingCheckoutTransitions PRIMARY KEY(TenantId,OrderId,Version));
            IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('Ordering.Checkouts') AND name='IX_CheckoutDeadline')
              CREATE INDEX IX_CheckoutDeadline ON Ordering.Checkouts(Active,Deadline) INCLUDE(TenantId,Id);
            IF OBJECT_ID('Ordering.SchemaVersions') IS NULL CREATE TABLE Ordering.SchemaVersions(Version int NOT NULL PRIMARY KEY);
            IF NOT EXISTS(SELECT 1 FROM Ordering.SchemaVersions WHERE Version=1) INSERT Ordering.SchemaVersions VALUES(1);
            """, c);
        await cmd.ExecuteNonQueryAsync(token);
    }

    public async Task<CheckoutProcess?> FindAsync(Guid tenant, Guid actor, Guid id, CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token);
        await using var cmd = Command(c, null, "SELECT Document FROM Ordering.Checkouts WHERE TenantId=@t AND ActorId=@a AND Id=@id",
            ("@t", tenant), ("@a", actor), ("@id", id));
        return await cmd.ExecuteScalarAsync(token) is string json ? Read(json) : null;
    }

    public async Task DemandStoreAsync(Guid tenant, Guid store, IReadOnlySet<int> numbers, CancellationToken token, bool allStores = false)
    {
        await using var c = await messages.OpenAsync(token);
        await using var cmd = Command(c, null, "SELECT Snapshot FROM Ordering.StoreProjection WHERE TenantId=@t AND StoreId=@s",
            ("@t", tenant), ("@s", store));
        if (await cmd.ExecuteScalarAsync(token) is not string json
            || !allStores && !numbers.Contains(JsonSerializer.Deserialize<StoreView>(json, IntegrationMessage.Json)!.StoreNumber))
            throw new CheckoutFault(404, "order_not_found");
    }

    public async Task<CheckoutProcess?> RetryAsync(Guid tenant, Guid actor, string key, CheckoutRequest input, CancellationToken token)
    {
        Validate(input, key, false);
        await using var c = await messages.OpenAsync(token);
        return await Previous(c, null, tenant, actor, key, Hash(input), token);
    }

    public async Task<CheckoutProcess> CreateAsync(Guid tenant, Guid actor, string key, CheckoutRequest input,
        CheckoutQuote quote, IReadOnlySet<int> storeNumbers, CancellationToken token, bool allStores = false)
    {
        Validate(input, key, false);
        await using var c = await messages.OpenAsync(token);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var hash = Hash(input);
        // Serialize the absent-key case before taking SQL key-range locks. In particular, an empty
        // table must not turn twenty concurrent retries into competing lock conversions.
        await using (var gate = Command(c, tx, "DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r;",
            ("@resource", "ordering-create:" + tenant.ToString("N") + ":" + actor.ToString("N") + ":" + Hash(key))))
            if (Convert.ToInt32(await gate.ExecuteScalarAsync(token)) < 0) throw new CheckoutFault(503, "checkout_busy");
        var previous = await Previous(c, tx, tenant, actor, key, hash, token);
        if (previous is not null) { await tx.CommitAsync(token); return previous; }
        Validate(input, key);
        await using (var abandoned = Command(c, tx, "SELECT 1 FROM Ordering.AbandonedKeys WHERE TenantId=@t AND ActorId=@a AND IdempotencyKey=@k",
            ("@t", tenant), ("@a", actor), ("@k", key)))
            if (await abandoned.ExecuteScalarAsync(token) is not null) throw new CheckoutFault(409, "checkout_attempt_abandoned");
        var now = await Now(c, tx, token);
        quote.Validate(tenant, actor, now);
        if (quote.Id != input.QuoteId) throw new CheckoutFault(409, "quote_mismatch");
        if (input.Promotion is { } promotion && promotion.Discount >= quote.Total) throw new CheckoutFault(400, "invalid_promotion_consent");
        // StoreNumber comes from signed claims, GUID mapping from the local Store projection.
        await using (var cmd = Command(c, tx, "SELECT Snapshot FROM Ordering.StoreProjection WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND StoreId=@s",
            ("@t", tenant), ("@s", input.StoreId)))
        {
            if (await cmd.ExecuteScalarAsync(token) is not string snapshot
                || !allStores && !storeNumbers.Contains(JsonSerializer.Deserialize<StoreView>(snapshot, IntegrationMessage.Json)!.StoreNumber))
                throw new CheckoutFault(404, "store_not_found");
        }
        var admission = await StoreProjection.CheckAdmissionAsync(c, tx, tenant, input.StoreId, now, TimeSpan.FromSeconds(60), input.Fulfillment, token);
        if (!admission.Allowed) throw new CheckoutFault(409, admission.Reason!);
        var state = new CheckoutProcess(Guid.NewGuid(), tenant, actor, input.StoreId, quote,
            now.AddMinutes(10), Guid.NewGuid(), input.PaymentMethod == "cod") { Fulfillment = input.Fulfillment, Delivery = input.Fulfillment == "delivery" ? input.Delivery : null, CustomerId = input.CustomerId,
                Promotion = input.Promotion, InventoryRequested = input.Promotion is null, Phase = input.Promotion is null ? CheckoutPhase.Reserving : CheckoutPhase.ReservingPromotion };
        await using (var cmd = Command(c, tx, "INSERT Ordering.Checkouts VALUES(@t,@id,@a,@k,@f,@d,@v,1,@json)",
            ("@t", tenant), ("@id", state.Id), ("@a", actor), ("@k", key), ("@f", hash),
            ("@d", state.Deadline), ("@v", state.Version), ("@json", Json(state)))) await cmd.ExecuteNonQueryAsync(token);
        await Enqueue(c, tx, state, input.Promotion is null ? "ReserveInventory.v1" : "ReservePromotion.v1", null, token);
        await tx.CommitAsync(token);
        return state;
    }

    public async Task<CheckoutProcess?> AbandonAsync(Guid tenant, Guid actor, string key, CancellationToken token)
    {
        ValidateKey(key);
        await using var c = await messages.OpenAsync(token);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        await using (var gate = Command(c, tx, "DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r;",
            ("@resource", "ordering-create:" + tenant.ToString("N") + ":" + actor.ToString("N") + ":" + Hash(key))))
            if (Convert.ToInt32(await gate.ExecuteScalarAsync(token)) < 0) throw new CheckoutFault(503, "checkout_busy");
        CheckoutProcess? previous;
        await using (var lookup = Command(c, tx, "SELECT Document FROM Ordering.Checkouts WITH(UPDLOCK,HOLDLOCK,INDEX(UQ_OrderingCheckoutKey)) WHERE TenantId=@t AND ActorId=@a AND IdempotencyKey=@k",
            ("@t", tenant), ("@a", actor), ("@k", key)))
            previous = await lookup.ExecuteScalarAsync(token) is string json ? Read(json) : null;
        if (previous is null)
        {
            await using var stop = Command(c, tx, "IF NOT EXISTS(SELECT 1 FROM Ordering.AbandonedKeys WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND ActorId=@a AND IdempotencyKey=@k) INSERT Ordering.AbandonedKeys(TenantId,ActorId,IdempotencyKey) VALUES(@t,@a,@k)",
                ("@t", tenant), ("@a", actor), ("@k", key)); await stop.ExecuteNonQueryAsync(token);
        }
        await tx.CommitAsync(token); return previous;
    }

    public async Task<CheckoutProcess> DeliveredAsync(Guid tenant, Guid actor, Guid id, long expectedVersion, CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var state = await Load(c, tx, tenant, id, token);
        if (state.ActorId != actor) throw new CheckoutFault(404, "order_not_found");
        if (state.Fulfillment != "delivery") throw new CheckoutFault(409, "not_delivery_order");
        if (state.Phase == CheckoutPhase.Completed) { await tx.CommitAsync(token); return state; }
        if (state.Version != expectedVersion) throw new CheckoutFault(412, "order_version_conflict");
        if (state.Phase != CheckoutPhase.OutForDelivery) throw new CheckoutFault(409, "order_not_dispatched");
        var result = state.Apply("DeliveryConfirmed", await Now(c, tx, token));
        await Save(c, tx, state, result.State, result.Commands, null, token); await tx.CommitAsync(token); return result.State;
    }

    public async Task<CheckoutProcess> CancelAsync(Guid tenant, Guid actor, Guid id, CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var state = await Load(c, tx, tenant, id, token);
        if (state.ActorId != actor) throw new CheckoutFault(404, "order_not_found");
        var result = state.Apply("Cancel", await Now(c, tx, token));
        await Save(c, tx, state, result.State, result.Commands, null, token);
        await tx.CommitAsync(token);
        return result.State;
    }

    public async Task HandleAsync(SqlConnection c, SqlTransaction tx, IntegrationMessage message, CancellationToken token)
    {
        if (message.Type == "InventoryReceived.v1") return; // Known stock event, not an order response.
        if (message.Type == "PaymentRefunded.v1") return; // Post-sale partial refund, not a checkout Saga acknowledgement.
        if (!Facts.Contains(message.Type)) throw new InvalidDataException("Unsupported checkout fact.");
        var state = await Load(c, tx, message.TenantId, message.AggregateId, token);
        if (message.Type.StartsWith("Promotion", StringComparison.Ordinal))
        {
            var p = message.Payload; var reported = p.GetProperty("promotion").Deserialize<CheckoutPromotion>(IntegrationMessage.Json);
            if (state.Promotion is null || reported != state.Promotion || p.GetProperty("grossAmount").GetDecimal() != state.Quote.Total
                || p.GetProperty("storeId").GetGuid() != state.StoreId || p.GetProperty("customerId").GetGuid() != state.CustomerId
                || p.GetProperty("actorId").GetGuid() != state.ActorId || p.GetProperty("currency").GetString() != "VND") throw new InvalidDataException("Promotion snapshot mismatch.");
            var kind = message.Type switch
            { "PromotionReserved" or "PromotionRejected" => "ReservePromotion.v1", "PromotionConfirmed" or "PromotionConfirmRejected" => "ConfirmPromotion.v1", "PromotionReleased" or "PromotionReleaseRejected" => "ReleasePromotion.v1", _ => null };
            if (kind is not null)
            {
                await using var check = Command(c, tx, "SELECT MessageId FROM Ordering.CheckoutEffects WHERE TenantId=@t AND OrderId=@o AND Kind=@kind", ("@t", state.TenantId), ("@o", state.Id), ("@kind", kind));
                if (await check.ExecuteScalarAsync(token) is not Guid expected || message.CausationId != expected) throw new InvalidDataException("Unrequested promotion effect.");
            }
            if (message.Type == "PromotionReserved")
            {
                var expiry = p.GetProperty("expiresAt").GetDateTimeOffset();
                if (expiry > state.Deadline || state.PromotionExpiresAt is { } saved && saved != expiry) throw new InvalidDataException("Promotion expiry mismatch.");
                state = state with { PromotionExpiresAt = expiry };
            }
        }
        else if (message.Type.StartsWith("Payment", StringComparison.Ordinal) || message.Type == "RefundCompleted")
        {
            var p = message.Payload;
            if (p.GetProperty("attemptId").GetGuid() != state.AttemptId || p.GetProperty("amount").GetDecimal() != state.PayableTotal
                || p.GetProperty("currency").GetString() != state.Quote.Currency)
                throw new InvalidDataException("Payment snapshot mismatch.");
            await using var check = Command(c, tx, "SELECT MessageId FROM Ordering.CheckoutEffects WHERE TenantId=@t AND OrderId=@id AND Kind=@kind",
                ("@t", state.TenantId), ("@id", state.Id), ("@kind", message.Type switch
                {
                    "RefundCompleted" => "RefundPayment.v1",
                    "PaymentCodRegistered" or "PaymentCodRejected" or "PaymentCodCollected" or "PaymentCodRefunded" => "RegisterCodPayment.v1",
                    "PaymentCodCancelled" or "PaymentCodCancelRejected" => "CancelCodPayment.v1",
                    _ => "RequestPayment.v1"
                }));
            if (await check.ExecuteScalarAsync(token) is not Guid expected) throw new InvalidDataException("Unrequested payment effect.");
            if (message.Type.StartsWith("PaymentCod", StringComparison.Ordinal) && message.Type is not ("PaymentCodCollected" or "PaymentCodRefunded")
                && message.CausationId != expected) throw new InvalidDataException("COD command result mismatch.");
        }
        else
        {
            if (message.Payload.GetProperty("storeId").GetGuid() != state.StoreId)
                throw new InvalidDataException("Store mismatch.");
            var required = message.Type switch
            {
                "InventoryReserved" or "InventoryRejected" => "ReserveInventory.v1",
                "InventoryCommitted" => "CommitInventory.v1", "InventoryReleased" => "ReleaseInventory.v1",
                "KitchenAccepted" or "KitchenRejected" => "RequestKitchenAcceptance.v1",
                "KitchenCancelled" or "KitchenCancelRejected" => "CancelKitchenAcceptance.v1",
                "KitchenStarted" or "KitchenStartRejected" => "StartKitchenPreparation.v1",
                _ => null
            };
            if (required is not null)
            {
                await using var cmd = Command(c, tx, "SELECT MessageId FROM Ordering.CheckoutEffects WHERE TenantId=@t AND OrderId=@id AND Kind=@kind",
                    ("@t", state.TenantId), ("@id", state.Id), ("@kind", required));
                if (await cmd.ExecuteScalarAsync(token) is not Guid expected || message.CausationId != expected)
                    throw new InvalidDataException("Unknown checkout command result.");
            }
        }
        var result = state.Apply(message.Type, await Now(c, tx, token));
        await Save(c, tx, state, result.State, result.Commands, message, token);
    }

    public async Task<bool> ExpireOneAsync(CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        CheckoutProcess? state;
        await using (var cmd = Command(c, tx, "SELECT TOP(1) Document FROM Ordering.Checkouts WITH(UPDLOCK,HOLDLOCK) WHERE Active=1 AND Deadline<=SYSUTCDATETIME() ORDER BY Deadline"))
            state = await cmd.ExecuteScalarAsync(token) is string json ? Read(json) : null;
        if (state is null) { await tx.CommitAsync(token); return false; }
        var result = state.Apply("Deadline", await Now(c, tx, token));
        await Save(c, tx, state, result.State, result.Commands, null, token);
        await tx.CommitAsync(token); return true;
    }

    private static async Task Save(SqlConnection c, SqlTransaction tx, CheckoutProcess old, CheckoutProcess next,
        string[] commands, IntegrationMessage? source, CancellationToken token)
    {
        if (next == old) return;
        var compensating = next.Phase is CheckoutPhase.Compensating or CheckoutPhase.RefundPending;
        var active = compensating || next.Phase is CheckoutPhase.Reserving or CheckoutPhase.AcceptingKitchen or CheckoutPhase.AwaitingPayment or CheckoutPhase.Committing or CheckoutPhase.ReservingPromotion or CheckoutPhase.ConfirmingPromotion;
        var due = next.PromotionState == ResourceState.Held && next.PromotionExpiresAt is { } expiry && expiry < next.Deadline ? expiry : next.Deadline;
        await using var update = Command(c, tx, "UPDATE Ordering.Checkouts SET Document=@j,Version=@v,Active=@active,Deadline=@due WHERE TenantId=@t AND Id=@id AND Version=@old",
            ("@j", Json(next)), ("@v", next.Version), ("@active", active), ("@t", next.TenantId), ("@id", next.Id), ("@old", old.Version),
            ("@due", compensating ? next.Deadline.AddMinutes(5) : due));
        if (await update.ExecuteNonQueryAsync(token) != 1) throw new InvalidOperationException("Checkout version conflict.");
        await using (var audit = Command(c, tx, "INSERT Ordering.CheckoutTransitions(TenantId,OrderId,Version,FromPhase,ToPhase,FactMessageId) VALUES(@t,@id,@v,@old,@new,@fact)",
            ("@t", next.TenantId), ("@id", next.Id), ("@v", next.Version), ("@old", old.Phase.ToString()),
            ("@new", next.Phase.ToString()), ("@fact", (object?)source?.MessageId ?? DBNull.Value))) await audit.ExecuteNonQueryAsync(token);
        foreach (var command in commands) await Enqueue(c, tx, next, command, source, token);
    }

    private static async Task Enqueue(SqlConnection c, SqlTransaction tx, CheckoutProcess s, string kind, IntegrationMessage? source, CancellationToken token)
    {
        await using var check = Command(c, tx, "SELECT 1 FROM Ordering.CheckoutEffects WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND OrderId=@id AND Kind=@kind",
            ("@t", s.TenantId), ("@id", s.Id), ("@kind", kind));
        if (await check.ExecuteScalarAsync(token) is not null) return;
        var commandId = Guid.NewGuid();
        var message = IntegrationMessage.Create(kind, s.TenantId, s.Id, s.Version,
            new { commandId, orderId = s.Id, storeId = s.StoreId, attemptId = s.AttemptId,
                actorId = s.ActorId, amount = s.PayableTotal, currency = s.Quote.Currency, expiresAt = s.Deadline,
                cashOnDelivery = s.CashOnDelivery, fulfillment = s.Fulfillment, customerId = s.CustomerId,
                promotion = s.Promotion, grossAmount = s.Quote.Total,
                lines = s.Quote.Lines.Select(l => new { l.ProductId, l.VariantId, l.Name, l.RecipeVersion, l.Quantity }), sagaVersion = s.Version },
            s.Id, source?.MessageId);
        var owner = kind.Contains("Promotion", StringComparison.Ordinal) ? "promotion" : kind.Contains("Inventory", StringComparison.Ordinal) ? "inventory"
            : kind.Contains("Kitchen", StringComparison.Ordinal) ? "kitchen"
            : kind.Contains("Payment", StringComparison.Ordinal) ? "payment" : "ordering";
        await MessageStore.EnqueueAsync(c, tx, $"pizza.{owner}.{(owner == "ordering" ? "events" : "commands")}.v1", message, token);
        await using var insert = Command(c, tx, "INSERT Ordering.CheckoutEffects VALUES(@t,@id,@kind,@message)",
            ("@t", s.TenantId), ("@id", s.Id), ("@kind", kind), ("@message", message.MessageId));
        await insert.ExecuteNonQueryAsync(token);
    }

    private static async Task<CheckoutProcess?> Previous(SqlConnection c, SqlTransaction? tx, Guid tenant, Guid actor,
        string key, string hash, CancellationToken token)
    {
        await using var cmd = Command(c, tx, "SELECT Fingerprint,Document FROM Ordering.Checkouts WITH(UPDLOCK,HOLDLOCK,INDEX(UQ_OrderingCheckoutKey)) WHERE TenantId=@t AND ActorId=@a AND IdempotencyKey=@k",
            ("@t", tenant), ("@a", actor), ("@k", key));
        await using var reader = await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        if (reader.GetString(0) != hash) throw new CheckoutFault(409, "idempotency_conflict");
        return Read(reader.GetString(1));
    }
    private static async Task<CheckoutProcess> Load(SqlConnection c, SqlTransaction tx, Guid tenant, Guid id, CancellationToken token)
    {
        await using var cmd = Command(c, tx, "SELECT Document FROM Ordering.Checkouts WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND Id=@id", ("@t", tenant), ("@id", id));
        return await cmd.ExecuteScalarAsync(token) is string json ? Read(json) : throw new CheckoutFault(404, "order_not_found");
    }
    private static void Validate(CheckoutRequest input, string key, bool validateDelivery = true)
    {
        ValidateKey(key);
        if (input.QuoteId == Guid.Empty || input.StoreId == Guid.Empty || input.CustomerId == Guid.Empty
            || input.Fulfillment is not ("delivery" or "carryout" or "dinein") || input.PaymentMethod is not ("vnpay" or "cod"))
            throw new CheckoutFault(400, "invalid_checkout_input");
        if (input.Promotion is { } promotion && (input.CustomerId is null || promotion.CampaignId == Guid.Empty || promotion.Version < 1
            || string.IsNullOrWhiteSpace(promotion.Code) || promotion.Code.Length is < 3 or > 32 || promotion.Code != promotion.Code.Trim().ToUpperInvariant()
            || promotion.Code.Any(c => !(c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_'))
            || promotion.Discount <= 0 || promotion.Discount != decimal.Truncate(promotion.Discount))) throw new CheckoutFault(400, "invalid_promotion_consent");
        if (validateDelivery && input.Fulfillment != "delivery" && input.Delivery is not null)
            throw new CheckoutFault(400, "unexpected_delivery_contact");
        if (validateDelivery && input.Fulfillment == "delivery" && (input.Delivery is not { } d || string.IsNullOrWhiteSpace(d.RecipientName)
            || d.RecipientName.Length > 100 || string.IsNullOrWhiteSpace(d.Address) || d.Address.Length > 500
            || string.IsNullOrWhiteSpace(d.Phone) || d.Phone.Length is < 7 or > 20 || d.Phone.Any(c => !char.IsDigit(c) && c is not ('+' or '-' or ' ' or '(' or ')'))))
            throw new CheckoutFault(400, "delivery_contact_required");
    }
    private static void ValidateKey(string key)
    { if (string.IsNullOrWhiteSpace(key) || key.Length > 128 || key.Any(c => c < 33 || c > 126)) throw new CheckoutFault(400, "invalid_idempotency_key"); }
    private static CheckoutProcess Read(string json) => JsonSerializer.Deserialize<CheckoutProcess>(json, IntegrationMessage.Json)!;
    private static string Json<T>(T input) => JsonSerializer.Serialize(input, IntegrationMessage.Json);
    private static string Hash<T>(T input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Json(input))));
    // Preserve hashes for requests created before the optional delivery contact field was added.
    private static string Hash(CheckoutRequest input) => input.Promotion is not null
        ? Hash(new { input.QuoteId, input.StoreId, input.Fulfillment, input.PaymentMethod, input.Delivery, input.CustomerId, input.Promotion })
        : input.CustomerId is not null
        ? Hash(new { input.QuoteId, input.StoreId, input.Fulfillment, input.PaymentMethod, input.Delivery, input.CustomerId })
        : input.Delivery is null
        ? Hash(new { input.QuoteId, input.StoreId, input.Fulfillment, input.PaymentMethod })
        : Hash(new { input.QuoteId, input.StoreId, input.Fulfillment, input.PaymentMethod, input.Delivery });
    private static async Task<DateTimeOffset> Now(SqlConnection c, SqlTransaction tx, CancellationToken token)
    {
        await using var cmd = Command(c, tx, "SELECT TODATETIMEOFFSET(SYSUTCDATETIME(),'+00:00')");
        return (DateTimeOffset)(await cmd.ExecuteScalarAsync(token))!;
    }
    private static SqlCommand Command(SqlConnection c, SqlTransaction? tx, string sql, params (string Name, object Value)[] parameters)
    {
        var cmd = new SqlCommand(sql, c, tx);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }
}
