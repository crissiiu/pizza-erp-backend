using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using PizzaERP.Customer.Application;
using PizzaERP.Customer.Domain;
using PizzaERP.Messaging.Kafka;

namespace PizzaERP.Customer.Infrastructure;

public sealed class CustomerStore(MessageStore messages, CustomerSettings settings) : IMessageHandler
{
    public static readonly string[] OrderFacts = ["OrderConfirmed", "OrderCompleted", "OrderCancelled", "OrderOutForDelivery", "OrderReady"];
    public static readonly string[] PaymentFacts = ["PaymentCodRegistered", "PaymentCodRejected", "PaymentCodCancelled", "PaymentCodCancelRejected", "PaymentCodCollected", "PaymentCodRefunded", "PaymentCaptured", "PaymentCapturedLate", "PaymentFailed", "PaymentUnknown", "RefundCompleted", "PaymentRefunded.v1"];
    public static void RequireDatabase(string connection, string expected)
    {
        if (!expected.StartsWith("PizzaERP_Customer", StringComparison.Ordinal) || new SqlConnectionStringBuilder(connection).InitialCatalog != expected)
            throw new InvalidOperationException("Explicit separate PizzaERP_Customer database required.");
    }
    public static async Task InitializeAsync(string connection, string expected, CancellationToken token = default)
    {
        RequireDatabase(connection, expected); await new MessageStore(connection).InitializeAsync(token);
        await using var c = new SqlConnection(connection); await c.OpenAsync(token);
        await using var cmd = new SqlCommand("""
            IF SCHEMA_ID('Customer') IS NULL EXEC('CREATE SCHEMA Customer');
            IF OBJECT_ID('Customer.Profiles') IS NULL CREATE TABLE Customer.Profiles(
              TenantId uniqueidentifier NOT NULL,Id uniqueidentifier NOT NULL,AccountId uniqueidentifier NULL,
              Name nvarchar(100) NOT NULL,Phone nvarchar(32) NULL,Email nvarchar(254) NULL,
              Version bigint NOT NULL,Anonymized bit NOT NULL,CreationId uniqueidentifier NOT NULL,Fingerprint char(64) NOT NULL,
              PRIMARY KEY(TenantId,Id),UNIQUE(TenantId,CreationId));
            IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('Customer.Profiles') AND name='UQ_CustomerAccount')
              CREATE UNIQUE INDEX UQ_CustomerAccount ON Customer.Profiles(TenantId,AccountId) WHERE AccountId IS NOT NULL;
            IF OBJECT_ID('Customer.Accounts') IS NULL CREATE TABLE Customer.Accounts(
              TenantId uniqueidentifier NOT NULL,CustomerId uniqueidentifier NOT NULL,Balance bigint NOT NULL,Version bigint NOT NULL,
              PRIMARY KEY(TenantId,CustomerId));
            IF OBJECT_ID('Customer.Ledger') IS NULL CREATE TABLE Customer.Ledger(
              Id uniqueidentifier NOT NULL PRIMARY KEY,TenantId uniqueidentifier NOT NULL,CustomerId uniqueidentifier NOT NULL,
              BusinessKey varchar(160) NOT NULL,Fingerprint char(64) NOT NULL,Kind varchar(32) NOT NULL,Points bigint NOT NULL CHECK(Points<>0),
              ReferenceId uniqueidentifier NOT NULL,RuleVersion int NULL,ActorId uniqueidentifier NULL,Reason nvarchar(256) NULL,
              AtUtc datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),UNIQUE(TenantId,BusinessKey));
            IF OBJECT_ID('Customer.Rules') IS NULL CREATE TABLE Customer.Rules(
              TenantId uniqueidentifier NOT NULL,Version int NOT NULL,VndPerPoint bigint NOT NULL CHECK(VndPerPoint>0),
              MaximumPoints bigint NOT NULL CHECK(MaximumPoints>0),ActorId uniqueidentifier NOT NULL,
              AtUtc datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),PRIMARY KEY(TenantId,Version));
            IF OBJECT_ID('Customer.OrderEffects') IS NULL CREATE TABLE Customer.OrderEffects(
              TenantId uniqueidentifier NOT NULL,OrderId uniqueidentifier NOT NULL,AttemptId uniqueidentifier NOT NULL,
              Amount decimal(18,0) NOT NULL CHECK(Amount>0),CustomerId uniqueidentifier NULL,Completed bit NOT NULL,
              CashOnDelivery bit NULL,RuleVersion int NULL,Credited bigint NOT NULL CHECK(Credited>=0),PRIMARY KEY(TenantId,OrderId));
            IF OBJECT_ID('Customer.MoneyFacts') IS NULL CREATE TABLE Customer.MoneyFacts(
              TenantId uniqueidentifier NOT NULL,OrderId uniqueidentifier NOT NULL,ReferenceId uniqueidentifier NOT NULL,
              Kind varchar(32) NOT NULL,Amount decimal(18,0) NOT NULL CHECK(Amount>0),IsCod bit NOT NULL,
              PRIMARY KEY(TenantId,OrderId,ReferenceId,Kind));
            IF OBJECT_ID('Customer.Audit') IS NULL CREATE TABLE Customer.Audit(
              Id bigint IDENTITY PRIMARY KEY,TenantId uniqueidentifier NOT NULL,CustomerId uniqueidentifier NOT NULL,
              ActorId uniqueidentifier NOT NULL,Action varchar(32) NOT NULL,AtUtc datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME());
            IF OBJECT_ID('Customer.SchemaVersions') IS NULL CREATE TABLE Customer.SchemaVersions(Version int PRIMARY KEY);
            IF NOT EXISTS(SELECT 1 FROM Customer.SchemaVersions WHERE Version=1) INSERT Customer.SchemaVersions VALUES(1);
            IF DATABASE_PRINCIPAL_ID('pizza_customer_runtime') IS NULL CREATE ROLE pizza_customer_runtime;
            GRANT SELECT,INSERT,UPDATE ON Customer.Profiles TO pizza_customer_runtime;
            GRANT SELECT,INSERT,UPDATE ON Customer.Accounts TO pizza_customer_runtime;
            GRANT SELECT,INSERT,UPDATE ON Customer.OrderEffects TO pizza_customer_runtime;
            GRANT SELECT,INSERT ON Customer.Ledger TO pizza_customer_runtime;
            GRANT SELECT,INSERT ON Customer.Rules TO pizza_customer_runtime;
            GRANT SELECT,INSERT ON Customer.MoneyFacts TO pizza_customer_runtime;
            GRANT SELECT,INSERT ON Customer.Audit TO pizza_customer_runtime;
            DENY UPDATE,DELETE ON Customer.Ledger TO pizza_customer_runtime;
            DENY UPDATE,DELETE ON Customer.Rules TO pizza_customer_runtime;
            DENY UPDATE,DELETE ON Customer.MoneyFacts TO pizza_customer_runtime;
            DENY UPDATE,DELETE ON Customer.Audit TO pizza_customer_runtime;
            GRANT SELECT ON Customer.SchemaVersions TO pizza_customer_runtime;
            GRANT SELECT,INSERT ON Messaging.Inbox TO pizza_customer_runtime;
            GRANT SELECT,INSERT,UPDATE ON Messaging.Outbox TO pizza_customer_runtime;
            GRANT SELECT,INSERT,UPDATE ON Messaging.Quarantine TO pizza_customer_runtime;
            """, c); await cmd.ExecuteNonQueryAsync(token);
    }

    public async Task<CustomerView> CreateAsync(CustomerActor actor, CustomerCreate input, bool self, CancellationToken token)
    {
        if (input.Profile is null) throw new CustomerFault(400, "customer_profile_required");
        Validate(actor, input.Profile); if (input.CommandId == Guid.Empty) throw new CustomerFault(400, "command_id_required");
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        await Gate(c, tx, actor.TenantId, "create:" + (self ? actor.ActorId : input.CommandId), token);
        var hash = Hash(new { input.Profile.Name, input.Profile.Phone, input.Profile.Email, self, account = self ? actor.ActorId : (Guid?)null });
        await using (var old = Cmd(c, tx, "SELECT Id,Fingerprint,Anonymized FROM Customer.Profiles WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND (CreationId=@key OR (@self=1 AND AccountId=@a))", ("@t", actor.TenantId), ("@key", input.CommandId), ("@self", self), ("@a", actor.ActorId)))
        {
            await using var r = await old.ExecuteReaderAsync(token);
            if (await r.ReadAsync(token))
            {
                var id = r.GetGuid(0); if (r.GetString(1) != hash || r.GetBoolean(2)) throw new CustomerFault(409, "customer_create_conflict");
                await r.DisposeAsync(); var value = (await Read(c, tx, actor.TenantId, id, token))!; await tx.CommitAsync(token); return value;
            }
        }
        var created = Guid.NewGuid();
        await using (var insert = Cmd(c, tx, "INSERT Customer.Profiles VALUES(@t,@id,@a,@name,@phone,@email,1,0,@key,@hash); INSERT Customer.Accounts VALUES(@t,@id,0,1);", ("@t", actor.TenantId), ("@id", created), ("@a", Db(self ? actor.ActorId : null)), ("@name", input.Profile.Name.Trim()), ("@phone", Db(Clean(input.Profile.Phone))), ("@email", Db(Clean(input.Profile.Email))), ("@key", input.CommandId), ("@hash", hash))) await insert.ExecuteNonQueryAsync(token);
        await Audit(c, tx, actor, created, "Created", token); var result = (await Read(c, tx, actor.TenantId, created, token))!; await tx.CommitAsync(token); return result;
    }
    public async Task<CustomerView?> FindAsync(CustomerActor actor, Guid? id, CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token);
        if (id is { } customer) return await Read(c, null, actor.TenantId, customer, token);
        await using var cmd = Cmd(c, null, "SELECT Id FROM Customer.Profiles WHERE TenantId=@t AND AccountId=@a", ("@t", actor.TenantId), ("@a", actor.ActorId));
        return await cmd.ExecuteScalarAsync(token) is Guid found ? await Read(c, null, actor.TenantId, found, token) : null;
    }
    public async Task<IReadOnlyList<CustomerView>> ListAsync(CustomerActor actor, int page, CancellationToken token)
    {
        if (page is < 1 or > 10000) throw new CustomerFault(400, "invalid_page");
        await using var c = await messages.OpenAsync(token); var ids = new List<Guid>();
        await using (var cmd = Cmd(c, null, "SELECT Id FROM Customer.Profiles WHERE TenantId=@t AND Anonymized=0 ORDER BY Id OFFSET @offset ROWS FETCH NEXT 50 ROWS ONLY", ("@t", actor.TenantId), ("@offset", (page - 1) * 50)))
        { await using var r = await cmd.ExecuteReaderAsync(token); while (await r.ReadAsync(token)) ids.Add(r.GetGuid(0)); }
        var result = new List<CustomerView>(); foreach (var id in ids) if (await Read(c, null, actor.TenantId, id, token) is { } item) result.Add(item); return result;
    }
    public async Task<CustomerView> UpdateAsync(CustomerActor actor, Guid id, CustomerInput input, bool anonymize, CancellationToken token)
    {
        Validate(actor, input, anonymize); if (input.ExpectedVersion < 1) throw new CustomerFault(400, "expected_version_required");
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        await Gate(c, tx, actor.TenantId, "account:" + id, token);
        var old = await Read(c, tx, actor.TenantId, id, token) ?? throw new CustomerFault(404, "customer_not_found");
        if (old.Anonymized && anonymize) { await tx.CommitAsync(token); return old; }
        if (old.Anonymized) throw new CustomerFault(409, "customer_anonymized");
        if (old.Version != input.ExpectedVersion) throw new CustomerFault(412, "customer_version_conflict");
        await using var update = Cmd(c, tx, "UPDATE Customer.Profiles SET Name=@name,Phone=@phone,Email=@email,Anonymized=@anon,Version=Version+1 WHERE TenantId=@t AND Id=@id", ("@t", actor.TenantId), ("@id", id), ("@name", anonymize ? "Anonymous" : input.Name.Trim()), ("@phone", Db(anonymize ? null : Clean(input.Phone))), ("@email", Db(anonymize ? null : Clean(input.Email))), ("@anon", anonymize)); await update.ExecuteNonQueryAsync(token);
        if (anonymize)
        { await using var scrub = Cmd(c, tx, "UPDATE Customer.Profiles SET Fingerprint=@hash WHERE TenantId=@t AND Id=@id", ("@hash", Hash(id)), ("@t", actor.TenantId), ("@id", id)); await scrub.ExecuteNonQueryAsync(token); }
        await Audit(c, tx, actor, id, anonymize ? "Anonymized" : "Updated", token); var result = (await Read(c, tx, actor.TenantId, id, token))!; await tx.CommitAsync(token); return result;
    }
    public async Task<IReadOnlyList<LoyaltyEntry>> HistoryAsync(CustomerActor actor, Guid id, CancellationToken token, int page = 1)
    {
        await using var c = await messages.OpenAsync(token); if (await Read(c, null, actor.TenantId, id, token) is null) throw new CustomerFault(404, "customer_not_found");
        if (page is < 1 or > 10000000) throw new CustomerFault(400, "invalid_page");
        await using var cmd = Cmd(c, null, "SELECT Id,Kind,Points,ReferenceId,RuleVersion,ActorId,Reason,AtUtc FROM Customer.Ledger WHERE TenantId=@t AND CustomerId=@id ORDER BY AtUtc,Id OFFSET @offset ROWS FETCH NEXT 200 ROWS ONLY", ("@t", actor.TenantId), ("@id", id), ("@offset", (page - 1) * 200));
        var result = new List<LoyaltyEntry>(); await using var r = await cmd.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token)) result.Add(new(r.GetGuid(0), r.GetString(1), r.GetInt64(2), r.GetGuid(3), r.IsDBNull(4) ? null : r.GetInt32(4), r.IsDBNull(5) ? null : r.GetGuid(5), r.IsDBNull(6) ? null : r.GetString(6), r.GetDateTimeOffset(7))); return result;
    }
    public async Task RecordExportAsync(CustomerActor actor, Guid id, CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(token);
        if (await Read(c, tx, actor.TenantId, id, token) is null) throw new CustomerFault(404, "customer_not_found");
        await Audit(c, tx, actor, id, "Exported", token); await tx.CommitAsync(token);
    }
    public async Task<LoyaltyRule?> RuleAsync(Guid tenant, CancellationToken token)
    { await using var c = await messages.OpenAsync(token); return await Rule(c, null, tenant, null, token); }
    public async Task<LoyaltyRule> ConfigureRuleAsync(CustomerActor actor, LoyaltyRuleInput input, CancellationToken token)
    {
        if (input.ExpectedVersion is < 0 or >= int.MaxValue || input.VndPerPoint is < 1 or > 1000000000000 || input.MaximumPointsPerOrder is < 1 or > 1000000000) throw new CustomerFault(400, "invalid_loyalty_rule");
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token); await Gate(c, tx, actor.TenantId, "rules", token);
        var previous = await Rule(c, tx, actor.TenantId, null, token); if ((previous?.Version ?? 0) != input.ExpectedVersion) throw new CustomerFault(412, "rule_version_conflict");
        var rule = new LoyaltyRule(input.ExpectedVersion + 1, input.VndPerPoint, input.MaximumPointsPerOrder);
        await using var cmd = Cmd(c, tx, "INSERT Customer.Rules(TenantId,Version,VndPerPoint,MaximumPoints,ActorId) VALUES(@t,@v,@rate,@cap,@actor)", ("@t", actor.TenantId), ("@v", rule.Version), ("@rate", rule.VndPerPoint), ("@cap", rule.MaximumPointsPerOrder), ("@actor", actor.ActorId)); await cmd.ExecuteNonQueryAsync(token); await tx.CommitAsync(token); return rule;
    }
    public async Task<CustomerView> ChangePointsAsync(CustomerActor actor, Guid id, LoyaltyCommand input, bool spend, CancellationToken token)
    {
        CustomerTelemetry.Adjustments.Add(1);
        if (!settings.LoyaltyEnabled) throw new CustomerFault(409, "loyalty_disabled");
        if (input.CommandId == Guid.Empty || input.Points == 0 || input.Points is < -1000000000 or > 1000000000 || spend && input.Points < 1 || string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Trim().Length is < 3 or > 256) throw new CustomerFault(400, "invalid_loyalty_command");
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        await Gate(c, tx, actor.TenantId, "command:" + input.CommandId, token); await Gate(c, tx, actor.TenantId, "account:" + id, token);
        var value = await Read(c, tx, actor.TenantId, id, token) ?? throw new CustomerFault(404, "customer_not_found"); if (value.Anonymized) throw new CustomerFault(409, "customer_anonymized");
        var points = spend ? -input.Points : input.Points; var kind = spend ? "Spend" : "Adjustment"; var key = "staff:" + input.CommandId; var hash = Hash(new { id, points, kind, reason = input.Reason.Trim(), actor.ActorId });
        if (!await Existing(c, tx, actor.TenantId, key, hash, token))
        {
            if (points < 0 && value.Balance < -points) throw new CustomerFault(409, "insufficient_points");
            await Entry(c, tx, actor.TenantId, id, key, hash, kind, points, input.CommandId, null, actor.ActorId, input.Reason.Trim(), token);
        }
        var result = (await Read(c, tx, actor.TenantId, id, token))!; await tx.CommitAsync(token); return result;
    }

    public async Task HandleAsync(SqlConnection c, SqlTransaction tx, IntegrationMessage m, CancellationToken token)
    {
        CustomerTelemetry.ProjectionLag.Record(Math.Max(0, (DateTimeOffset.UtcNow - m.OccurredAtUtc).TotalSeconds));
        if (m.Type is not ("OrderCompleted" or "PaymentCodCollected" or "PaymentCodRefunded" or "PaymentCaptured" or "PaymentCapturedLate" or "RefundCompleted" or "PaymentRefunded.v1"))
        { if (OrderFacts.Contains(m.Type) || PaymentFacts.Contains(m.Type)) return; throw new InvalidDataException("Unsupported customer fact."); }
        var p = m.Payload; var order = m.AggregateId; var attempt = p.GetProperty("attemptId").GetGuid(); var amount = p.GetProperty("amount").GetDecimal();
        var orderAmount = m.Type == "PaymentRefunded.v1" ? p.GetProperty("orderAmount").GetDecimal() : amount;
        if (attempt == Guid.Empty || amount <= 0 || amount > 999999999999999999m || decimal.Truncate(amount) != amount || orderAmount < amount || orderAmount > 999999999999999999m || decimal.Truncate(orderAmount) != orderAmount || p.GetProperty("currency").GetString() != "VND") throw new InvalidDataException("Invalid loyalty money snapshot.");
        await Gate(c, tx, m.TenantId, "order:" + order, token);
        await using (var ensure = Cmd(c, tx, "IF NOT EXISTS(SELECT 1 FROM Customer.OrderEffects WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND OrderId=@o) INSERT Customer.OrderEffects VALUES(@t,@o,@a,@amount,NULL,0,NULL,NULL,0); IF EXISTS(SELECT 1 FROM Customer.OrderEffects WHERE TenantId=@t AND OrderId=@o AND (AttemptId<>@a OR (@partial=0 AND Amount<>@amount))) THROW 51000,'Conflicting loyalty order snapshot',1;", ("@t", m.TenantId), ("@o", order), ("@a", attempt), ("@amount", m.Type == "PaymentRefunded.v1" ? p.GetProperty("orderAmount").GetDecimal() : amount), ("@partial", false))) await ensure.ExecuteNonQueryAsync(token);
        if (m.Type == "OrderCompleted")
        {
            var customer = p.TryGetProperty("customerId", out var customerValue) && customerValue.ValueKind != JsonValueKind.Null ? customerValue.GetGuid() : (Guid?)null;
            if (customer == Guid.Empty) throw new InvalidDataException("Invalid customer reference.");
            var cod = p.GetProperty("cashOnDelivery").GetBoolean();
            await using var old = Cmd(c, tx, "SELECT Completed,CustomerId,CashOnDelivery FROM Customer.OrderEffects WHERE TenantId=@t AND OrderId=@o", ("@t", m.TenantId), ("@o", order));
            bool completed; Guid? savedCustomer; bool? savedCod;
            await using (var r = await old.ExecuteReaderAsync(token)) { await r.ReadAsync(token); completed = r.GetBoolean(0); savedCustomer = r.IsDBNull(1) ? null : r.GetGuid(1); savedCod = r.IsDBNull(2) ? null : r.GetBoolean(2); }
            if (completed && (customer != savedCustomer || cod != savedCod)) throw new InvalidDataException("Customer assignment is immutable after completion.");
            if (!completed)
            {
                var rule = settings.LoyaltyEnabled ? await Rule(c, tx, m.TenantId, null, token) : null;
                await using var update = Cmd(c, tx, "UPDATE Customer.OrderEffects SET Completed=1,CustomerId=@customer,CashOnDelivery=@cod,RuleVersion=@rule WHERE TenantId=@t AND OrderId=@o", ("@t", m.TenantId), ("@o", order), ("@customer", Db(customer)), ("@cod", cod), ("@rule", Db(rule?.Version))); await update.ExecuteNonQueryAsync(token);
            }
        }
        else
        {
            var refund = m.Type is "PaymentCodRefunded" or "RefundCompleted" or "PaymentRefunded.v1";
            var reference = m.Type.StartsWith("PaymentCod", StringComparison.Ordinal) ? p.GetProperty("receiptId").GetGuid() : m.Type == "PaymentRefunded.v1" ? p.GetProperty("refundId").GetGuid() : attempt;
            if (reference == Guid.Empty) throw new InvalidDataException("Money reference required.");
            var cod = m.Type.StartsWith("PaymentCod", StringComparison.Ordinal); var kind = refund ? "Refund" : "Captured";
            await using var fact = Cmd(c, tx, "IF EXISTS(SELECT 1 FROM Customer.MoneyFacts WHERE TenantId=@t AND OrderId=@o AND ReferenceId=@ref AND Kind=@kind AND (Amount<>@amount OR IsCod<>@cod)) THROW 51000,'Conflicting loyalty money fact',1; IF NOT EXISTS(SELECT 1 FROM Customer.MoneyFacts WHERE TenantId=@t AND OrderId=@o AND ReferenceId=@ref AND Kind=@kind) INSERT Customer.MoneyFacts VALUES(@t,@o,@ref,@kind,@amount,@cod);", ("@t", m.TenantId), ("@o", order), ("@ref", reference), ("@kind", kind), ("@amount", amount), ("@cod", cod)); await fact.ExecuteNonQueryAsync(token);
        }
        await Reconcile(c, tx, m.TenantId, order, token);
    }
    private async Task Reconcile(SqlConnection c, SqlTransaction tx, Guid tenant, Guid order, CancellationToken token)
    {
        Guid? customer; decimal amount; int? version; long credited; bool completed; bool? cod;
        await using (var cmd = Cmd(c, tx, "SELECT CustomerId,Amount,RuleVersion,Credited,Completed,CashOnDelivery FROM Customer.OrderEffects WHERE TenantId=@t AND OrderId=@o", ("@t", tenant), ("@o", order)))
        { await using var r = await cmd.ExecuteReaderAsync(token); await r.ReadAsync(token); customer = r.IsDBNull(0) ? null : r.GetGuid(0); amount = r.GetDecimal(1); version = r.IsDBNull(2) ? null : r.GetInt32(2); credited = r.GetInt64(3); completed = r.GetBoolean(4); cod = r.IsDBNull(5) ? null : r.GetBoolean(5); }
        decimal captured, refunded;
        await using (var cmd = Cmd(c, tx, "SELECT COALESCE(SUM(CASE WHEN Kind='Captured' THEN Amount ELSE 0 END),0),COALESCE(SUM(CASE WHEN Kind='Refund' THEN Amount ELSE 0 END),0) FROM Customer.MoneyFacts WHERE TenantId=@t AND OrderId=@o AND (@cod IS NULL OR IsCod=@cod)", ("@t", tenant), ("@o", order), ("@cod", Db(cod))))
        { await using var r = await cmd.ExecuteReaderAsync(token); await r.ReadAsync(token); captured = r.GetDecimal(0); refunded = r.GetDecimal(1); }
        if (captured > amount || refunded > amount) throw new InvalidDataException("Money effects exceed order total.");
        if (customer is null || !completed || version is null) return;
        await Gate(c, tx, tenant, "account:" + customer, token);
        var profile = await Read(c, tx, tenant, customer.Value, token); if (profile is null) throw new InvalidOperationException("Customer profile not projected.");
        var rule = (await Rule(c, tx, tenant, version, token))!;
        var target = captured == amount ? LoyaltyPolicy.Earn(amount, refunded, rule.VndPerPoint, rule.MaximumPointsPerOrder) : 0;
        // While paused, reversals still remove unearned points. New credits stay pending on the durable order.
        if ((!settings.LoyaltyEnabled || profile.Anonymized) && target > credited) return;
        if (target == credited) return;
        var key = $"order:{order:N}:net:{target}"; var hash = Hash(new { customer, order, target, version });
        if (!await Existing(c, tx, tenant, key, hash, token)) await Entry(c, tx, tenant, customer.Value, key, hash, target > credited ? "Earn" : "Reversal", target - credited, order, version, null, null, token);
        await using var update = Cmd(c, tx, "UPDATE Customer.OrderEffects SET Credited=@target WHERE TenantId=@t AND OrderId=@o", ("@t", tenant), ("@o", order), ("@target", target)); await update.ExecuteNonQueryAsync(token);
    }

    private static async Task Entry(SqlConnection c, SqlTransaction tx, Guid tenant, Guid customer, string key, string hash, string kind, long points, Guid reference, int? rule, Guid? actor, string? reason, CancellationToken token)
    {
        var id = Guid.NewGuid(); long version;
        await using (var cmd = Cmd(c, tx, "INSERT Customer.Ledger(Id,TenantId,CustomerId,BusinessKey,Fingerprint,Kind,Points,ReferenceId,RuleVersion,ActorId,Reason) VALUES(@id,@t,@c,@key,@hash,@kind,@points,@ref,@rule,@actor,@reason); UPDATE Customer.Accounts SET Balance=Balance+@points,Version=Version+1 OUTPUT inserted.Version WHERE TenantId=@t AND CustomerId=@c;", ("@id", id), ("@t", tenant), ("@c", customer), ("@key", key), ("@hash", hash), ("@kind", kind), ("@points", points), ("@ref", reference), ("@rule", Db(rule)), ("@actor", Db(actor)), ("@reason", Db(reason)))) version = (long)(await cmd.ExecuteScalarAsync(token))!;
        await MessageStore.EnqueueAsync(c, tx, "pizza.customer.events.v1", IntegrationMessage.Create("LoyaltyChanged.v1", tenant, customer, version, new { entryId = id, customerId = customer, points, kind, referenceId = reference, ruleVersion = rule }, reference), token);
    }
    private static async Task<bool> Existing(SqlConnection c, SqlTransaction tx, Guid tenant, string key, string hash, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, "SELECT Fingerprint FROM Customer.Ledger WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND BusinessKey=@key", ("@t", tenant), ("@key", key));
        if (await cmd.ExecuteScalarAsync(token) is not string saved) return false; if (saved != hash) throw new CustomerFault(409, "loyalty_idempotency_conflict"); CustomerTelemetry.BusinessDuplicates.Add(1); return true;
    }
    private static async Task<LoyaltyRule?> Rule(SqlConnection c, SqlTransaction? tx, Guid tenant, int? version, CancellationToken token)
    { await using var cmd = Cmd(c, tx, "SELECT TOP(1) Version,VndPerPoint,MaximumPoints FROM Customer.Rules WHERE TenantId=@t AND (@v IS NULL OR Version=@v) ORDER BY Version DESC", ("@t", tenant), ("@v", Db(version))); await using var r = await cmd.ExecuteReaderAsync(token); return await r.ReadAsync(token) ? new(r.GetInt32(0), r.GetInt64(1), r.GetInt64(2)) : null; }
    public async Task<bool> ReconcileOneAsync(CancellationToken token)
    {
        if (!settings.LoyaltyEnabled) return false;
        await using var c = await messages.OpenAsync(token); Guid tenant, order;
        await using (var cmd = Cmd(c, null, """
            SELECT TOP(1) e.TenantId,e.OrderId FROM Customer.OrderEffects e
            JOIN Customer.Profiles p ON p.TenantId=e.TenantId AND p.Id=e.CustomerId AND p.Anonymized=0
            JOIN Customer.Rules r ON r.TenantId=e.TenantId AND r.Version=e.RuleVersion
            CROSS APPLY(SELECT COALESCE(SUM(CASE WHEN Kind='Captured' THEN Amount ELSE 0 END),0) Captured,
              COALESCE(SUM(CASE WHEN Kind='Refund' THEN Amount ELSE 0 END),0) Refunded
              FROM Customer.MoneyFacts m WHERE m.TenantId=e.TenantId AND m.OrderId=e.OrderId AND m.IsCod=e.CashOnDelivery) money
            CROSS APPLY(SELECT CASE WHEN money.Captured=e.Amount THEN FLOOR((e.Amount-money.Refunded)/r.VndPerPoint) ELSE 0 END Points) earn
            WHERE e.Completed=1 AND e.Credited<>CASE WHEN earn.Points>r.MaximumPoints THEN r.MaximumPoints ELSE earn.Points END
            ORDER BY e.TenantId,e.OrderId
            """))
        { await using var reader = await cmd.ExecuteReaderAsync(token); if (!await reader.ReadAsync(token)) return false; tenant = reader.GetGuid(0); order = reader.GetGuid(1); }
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        await Gate(c, tx, tenant, "order:" + order, token); await Reconcile(c, tx, tenant, order, token); await tx.CommitAsync(token); return true;
    }
    public async Task<(long DebtAccounts, long MissingRules)> MetricsAsync(CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token); await using var cmd = Cmd(c, null, "SELECT (SELECT COUNT_BIG(*) FROM Customer.Accounts WHERE Balance<0),(SELECT COUNT_BIG(*) FROM Customer.OrderEffects WHERE Completed=1 AND CustomerId IS NOT NULL AND RuleVersion IS NULL)");
        await using var r = await cmd.ExecuteReaderAsync(token); await r.ReadAsync(token); return (r.GetInt64(0), r.GetInt64(1));
    }
    private static async Task<CustomerView?> Read(SqlConnection c, SqlTransaction? tx, Guid tenant, Guid id, CancellationToken token)
    { await using var cmd = Cmd(c, tx, "SELECT p.AccountId,p.Name,p.Phone,p.Email,p.Version,p.Anonymized,a.Balance FROM Customer.Profiles p JOIN Customer.Accounts a ON a.TenantId=p.TenantId AND a.CustomerId=p.Id WHERE p.TenantId=@t AND p.Id=@id", ("@t", tenant), ("@id", id)); await using var r = await cmd.ExecuteReaderAsync(token); return await r.ReadAsync(token) ? new(id, r.IsDBNull(0) ? null : r.GetGuid(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetInt64(4), r.GetBoolean(5), r.GetInt64(6)) : null; }
    private static async Task Audit(SqlConnection c, SqlTransaction tx, CustomerActor actor, Guid id, string action, CancellationToken token)
    { await using var cmd = Cmd(c, tx, "INSERT Customer.Audit(TenantId,CustomerId,ActorId,Action) VALUES(@t,@id,@a,@action)", ("@t", actor.TenantId), ("@id", id), ("@a", actor.ActorId), ("@action", action)); await cmd.ExecuteNonQueryAsync(token); }
    private static async Task Gate(SqlConnection c, SqlTransaction tx, Guid tenant, string key, CancellationToken token)
    { await using var cmd = Cmd(c, tx, "DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r;", ("@key", $"customer:{tenant:N}:{key}")); if (Convert.ToInt32(await cmd.ExecuteScalarAsync(token)) < 0) throw new CustomerFault(503, "customer_busy"); }
    private static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, IntegrationMessage.Json))));
    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    private static object Db(object? value) => value ?? DBNull.Value;
    private static void Validate(CustomerActor actor, CustomerInput input, bool anonymize = false)
    {
        if (actor.TenantId == Guid.Empty || actor.ActorId == Guid.Empty) throw new CustomerFault(403, "customer_actor_required");
        if (!anonymize && (string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length > 100 || input.Phone?.Length > 32 || input.Email?.Length > 254 || input.Email is { Length: > 0 } email && !System.Net.Mail.MailAddress.TryCreate(email, out _))) throw new CustomerFault(400, "invalid_customer_profile");
    }
    private static SqlCommand Cmd(SqlConnection c, SqlTransaction? tx, string sql, params (string Name, object Value)[] values)
    { var cmd = new SqlCommand(sql, c, tx); foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value); return cmd; }
}
