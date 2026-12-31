using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Promotion.Application;
using PizzaERP.Promotion.Domain;
namespace PizzaERP.Promotion.Infrastructure;

public sealed partial class PromotionStore : IMessageHandler
{
    private readonly MessageStore messages;
    private readonly PromotionSettings settings;
    public PromotionStore(MessageStore messages, PromotionSettings settings) { this.messages = messages; this.settings = settings; }
    public static readonly string[] Commands = ["ReservePromotion.v1", "ConfirmPromotion.v1", "ReleasePromotion.v1"];
    public static readonly string[] StoreFacts = ["StoreUpdated.v1", "StoreOpened.v1", "StoreClosed.v1"];
    public static void RequireDatabase(string connection, string expected)
    {
        if (!expected.StartsWith("PizzaERP_Promotion", StringComparison.Ordinal) || new SqlConnectionStringBuilder(connection).InitialCatalog != expected)
            throw new InvalidOperationException("Explicit separate PizzaERP_Promotion database required.");
    }
    public static async Task InitializeAsync(string connection, string expected, CancellationToken token = default)
    {
        RequireDatabase(connection, expected); await new MessageStore(connection).InitializeAsync(token);
        await using var c = new SqlConnection(connection); await c.OpenAsync(token);
        await using var cmd = new SqlCommand("""
            IF SCHEMA_ID('Promotion') IS NULL EXEC('CREATE SCHEMA Promotion');
            IF OBJECT_ID('Promotion.Campaigns') IS NULL CREATE TABLE Promotion.Campaigns(
              TenantId uniqueidentifier NOT NULL,Id uniqueidentifier NOT NULL,Code varchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
              CurrentVersion int NOT NULL,PRIMARY KEY(TenantId,Id),UNIQUE(TenantId,Code));
            IF OBJECT_ID('Promotion.Versions') IS NULL CREATE TABLE Promotion.Versions(
              TenantId uniqueidentifier NOT NULL,CampaignId uniqueidentifier NOT NULL,Version int NOT NULL,
              Definition nvarchar(max) NOT NULL CHECK(ISJSON(Definition)=1),ActorId uniqueidentifier NOT NULL,
              AtUtc datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),PRIMARY KEY(TenantId,CampaignId,Version));
            IF OBJECT_ID('Promotion.Counters') IS NULL CREATE TABLE Promotion.Counters(
              TenantId uniqueidentifier NOT NULL,CampaignId uniqueidentifier NOT NULL,CustomerId uniqueidentifier NOT NULL,
              Held int NOT NULL CHECK(Held>=0),Redeemed int NOT NULL CHECK(Redeemed>=0),PRIMARY KEY(TenantId,CampaignId,CustomerId));
            IF OBJECT_ID('Promotion.Reservations') IS NULL CREATE TABLE Promotion.Reservations(
              TenantId uniqueidentifier NOT NULL,OrderId uniqueidentifier NOT NULL,CampaignId uniqueidentifier NOT NULL,
              CustomerId uniqueidentifier NOT NULL,State varchar(20) NOT NULL,Version bigint NOT NULL,
              ExpiresAt datetimeoffset NOT NULL,Document nvarchar(max) NOT NULL CHECK(ISJSON(Document)=1),Fingerprint char(64) NOT NULL,
              PRIMARY KEY(TenantId,OrderId));
            IF OBJECT_ID('Promotion.Redemptions') IS NULL CREATE TABLE Promotion.Redemptions(
              TenantId uniqueidentifier NOT NULL,OrderId uniqueidentifier NOT NULL,CampaignId uniqueidentifier NOT NULL,
              CustomerId uniqueidentifier NOT NULL,Discount decimal(18,0) NOT NULL CHECK(Discount>0),
              AtUtc datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),PRIMARY KEY(TenantId,OrderId));
            IF OBJECT_ID('Promotion.Transitions') IS NULL CREATE TABLE Promotion.Transitions(
              TenantId uniqueidentifier NOT NULL,OrderId uniqueidentifier NOT NULL,Version bigint NOT NULL,State varchar(20) NOT NULL,
              MessageId uniqueidentifier NULL,AtUtc datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),PRIMARY KEY(TenantId,OrderId,Version));
            IF OBJECT_ID('Promotion.Commands') IS NULL CREATE TABLE Promotion.Commands(
              TenantId uniqueidentifier NOT NULL,CommandId uniqueidentifier NOT NULL,Fingerprint char(64) NOT NULL,
              PRIMARY KEY(TenantId,CommandId));
            IF OBJECT_ID('Promotion.AdminCommands') IS NULL CREATE TABLE Promotion.AdminCommands(
              TenantId uniqueidentifier NOT NULL,CommandId uniqueidentifier NOT NULL,Fingerprint char(64) NOT NULL,
              Reply nvarchar(max) NOT NULL CHECK(ISJSON(Reply)=1),PRIMARY KEY(TenantId,CommandId));
            IF OBJECT_ID('Promotion.StoreScopes') IS NULL CREATE TABLE Promotion.StoreScopes(
              TenantId uniqueidentifier NOT NULL,StoreId uniqueidentifier NOT NULL,StoreNumber int NOT NULL,IsOpen bit NOT NULL,
              SourceVersion bigint NOT NULL,PRIMARY KEY(TenantId,StoreId),UNIQUE(TenantId,StoreNumber));
            IF OBJECT_ID('Promotion.SchemaVersions') IS NULL CREATE TABLE Promotion.SchemaVersions(Version int PRIMARY KEY);
            IF NOT EXISTS(SELECT 1 FROM Promotion.SchemaVersions WHERE Version=1) INSERT Promotion.SchemaVersions VALUES(1);
            IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('Promotion.Reservations') AND name='IX_PromotionExpiry')
              CREATE INDEX IX_PromotionExpiry ON Promotion.Reservations(State,ExpiresAt) INCLUDE(TenantId,OrderId);
            IF DATABASE_PRINCIPAL_ID('pizza_promotion_runtime') IS NULL CREATE ROLE pizza_promotion_runtime;
            GRANT SELECT,INSERT,UPDATE ON Promotion.Campaigns TO pizza_promotion_runtime;
            GRANT SELECT,INSERT,UPDATE ON Promotion.Counters TO pizza_promotion_runtime;
            GRANT SELECT,INSERT,UPDATE ON Promotion.Reservations TO pizza_promotion_runtime;
            GRANT SELECT,INSERT,UPDATE ON Promotion.StoreScopes TO pizza_promotion_runtime;
            GRANT SELECT,INSERT ON Promotion.Versions TO pizza_promotion_runtime;
            GRANT SELECT,INSERT ON Promotion.Redemptions TO pizza_promotion_runtime;
            GRANT SELECT,INSERT ON Promotion.Transitions TO pizza_promotion_runtime;
            GRANT SELECT,INSERT ON Promotion.Commands TO pizza_promotion_runtime;
            GRANT SELECT,INSERT ON Promotion.AdminCommands TO pizza_promotion_runtime;
            DENY UPDATE,DELETE ON Promotion.Versions TO pizza_promotion_runtime;
            DENY UPDATE,DELETE ON Promotion.Redemptions TO pizza_promotion_runtime;
            DENY UPDATE,DELETE ON Promotion.Transitions TO pizza_promotion_runtime;
            DENY UPDATE,DELETE ON Promotion.Commands TO pizza_promotion_runtime;
            DENY UPDATE,DELETE ON Promotion.AdminCommands TO pizza_promotion_runtime;
            GRANT SELECT ON Promotion.SchemaVersions TO pizza_promotion_runtime;
            GRANT SELECT,INSERT ON Messaging.Inbox TO pizza_promotion_runtime;
            GRANT SELECT,INSERT,UPDATE ON Messaging.Outbox TO pizza_promotion_runtime;
            GRANT SELECT,INSERT,UPDATE ON Messaging.Quarantine TO pizza_promotion_runtime;
            """, c); await cmd.ExecuteNonQueryAsync(token);
    }

    public async Task<CampaignView> SaveCampaignAsync(PromotionActor actor, CampaignSave input, CancellationToken token)
    {
        ValidateActor(actor); if (input.CommandId == Guid.Empty || input.ExpectedVersion is < 0 or >= int.MaxValue || input.Definition is null) throw new PromotionFault(400, "invalid_campaign_command");
        input.Definition.Validate(); var definition = input.Definition with { Code = input.Definition.NormalizedCode, StoreIds = input.Definition.StoreIds.Order().ToArray() };
        var fingerprint = Hash(new { input.ExpectedVersion, definition, actor.ActorId });
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        await Gate(c, tx, actor.TenantId, "admin:" + input.CommandId, token); await Gate(c, tx, actor.TenantId, "campaign:" + definition.Code, token);
        foreach (var store in definition.StoreIds) await Demand(c, tx, actor, store, false, token);
        await using (var check = Cmd(c, tx, "SELECT Fingerprint,Reply FROM Promotion.AdminCommands WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND CommandId=@key", ("@t", actor.TenantId), ("@key", input.CommandId)))
        {
            await using var r = await check.ExecuteReaderAsync(token);
            if (await r.ReadAsync(token))
            { if (r.GetString(0) != fingerprint) throw new PromotionFault(409, "campaign_idempotency_conflict"); var saved = JsonSerializer.Deserialize<CampaignView>(r.GetString(1), IntegrationMessage.Json)!; await r.DisposeAsync(); await tx.CommitAsync(token); return saved; }
        }
        var previous = await Campaign(c, tx, actor.TenantId, definition.Code, null, token);
        if ((previous?.Version ?? 0) != input.ExpectedVersion) throw new PromotionFault(412, "campaign_version_conflict");
        var id = previous?.Id ?? Guid.NewGuid(); var version = input.ExpectedVersion + 1;
        if (previous is not null)
        {
            // Changing a limit never resets existing holds/redemptions, including older versions.
            if (previous.Held + previous.Redeemed > definition.GlobalLimit) throw new PromotionFault(409, "campaign_limit_below_usage");
            await using var used = Cmd(c, tx, "SELECT COALESCE(MAX(Held+Redeemed),0) FROM Promotion.Counters WHERE TenantId=@t AND CampaignId=@id AND CustomerId<>@global", ("@t", actor.TenantId), ("@id", id), ("@global", Guid.Empty));
            if (Convert.ToInt32(await used.ExecuteScalarAsync(token)) > definition.PerCustomerLimit) throw new PromotionFault(409, "customer_limit_below_usage");
        }
        else
        {
            await using var insert = Cmd(c, tx, "INSERT Promotion.Campaigns VALUES(@t,@id,@code,0); INSERT Promotion.Counters VALUES(@t,@id,@global,0,0);", ("@t", actor.TenantId), ("@id", id), ("@code", definition.Code), ("@global", Guid.Empty)); await insert.ExecuteNonQueryAsync(token);
        }
        await using (var save = Cmd(c, tx, "INSERT Promotion.Versions(TenantId,CampaignId,Version,Definition,ActorId) VALUES(@t,@id,@v,@json,@actor); UPDATE Promotion.Campaigns SET CurrentVersion=@v WHERE TenantId=@t AND Id=@id;", ("@t", actor.TenantId), ("@id", id), ("@v", version), ("@json", Json(definition)), ("@actor", actor.ActorId))) await save.ExecuteNonQueryAsync(token);
        var result = new CampaignView(id, version, definition, previous?.Held ?? 0, previous?.Redeemed ?? 0);
        await using (var command = Cmd(c, tx, "INSERT Promotion.AdminCommands VALUES(@t,@key,@hash,@reply)", ("@t", actor.TenantId), ("@key", input.CommandId), ("@hash", fingerprint), ("@reply", Json(result)))) await command.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token); return result;
    }
    public async Task<IReadOnlyList<CampaignView>> CampaignsAsync(PromotionActor actor, int page, CancellationToken token)
    {
        ValidateActor(actor); if (page is < 1 or > 10000) throw new PromotionFault(400, "invalid_page");
        await using var c = await messages.OpenAsync(token); var codes = new List<string>();
        await using (var cmd = Cmd(c, null, "SELECT c.Code FROM Promotion.Campaigns c JOIN Promotion.Versions v ON v.TenantId=c.TenantId AND v.CampaignId=c.Id AND v.Version=c.CurrentVersion WHERE c.TenantId=@t AND (@all=1 OR NOT EXISTS(SELECT 1 FROM OPENJSON(v.Definition,'$.storeIds') ids WHERE NOT EXISTS(SELECT 1 FROM Promotion.StoreScopes s WHERE s.TenantId=c.TenantId AND s.StoreId=TRY_CONVERT(uniqueidentifier,ids.value) AND s.StoreNumber IN(SELECT CONVERT(int,value) FROM OPENJSON(@numbers))))) ORDER BY c.Code OFFSET @offset ROWS FETCH NEXT 50 ROWS ONLY", ("@t", actor.TenantId), ("@all", actor.AllStores), ("@numbers", Json(actor.Stores)), ("@offset", (page - 1) * 50)))
        { await using var r = await cmd.ExecuteReaderAsync(token); while (await r.ReadAsync(token)) codes.Add(r.GetString(0)); }
        var result = new List<CampaignView>(); foreach (var code in codes) if (await Campaign(c, null, actor.TenantId, code, null, token) is { } campaign) result.Add(campaign); return result;
    }
    public async Task<IReadOnlyList<PromotionStoreScope>> StoresAsync(PromotionActor actor, CancellationToken token)
    {
        ValidateActor(actor); await using var c = await messages.OpenAsync(token);
        await using var cmd = Cmd(c, null, "SELECT TOP(100) StoreId,StoreNumber,IsOpen FROM Promotion.StoreScopes WHERE TenantId=@t AND (@all=1 OR StoreNumber IN(SELECT CONVERT(int,value) FROM OPENJSON(@numbers))) ORDER BY StoreNumber", ("@t", actor.TenantId), ("@all", actor.AllStores), ("@numbers", Json(actor.Stores)));
        var result = new List<PromotionStoreScope>(); await using var r = await cmd.ExecuteReaderAsync(token); while (await r.ReadAsync(token)) result.Add(new(r.GetGuid(0), r.GetInt32(1), r.GetBoolean(2))); return result;
    }
    // The HTTP application resolves and validates Catalog quote ownership and Customer selection first.
    public async Task<PromotionPreviewResult> PreviewAsync(PromotionActor actor, PromotionPreview input, decimal gross, DateTimeOffset quoteExpiry, CancellationToken token)
    {
        ValidateActor(actor); if (!settings.Enabled) throw new PromotionFault(409, "promotion_disabled");
        var code = Normalize(input.Code);
        if (input.QuoteId == Guid.Empty || input.CustomerId == Guid.Empty || gross <= 1 || gross > 999999999999999999m || gross != decimal.Truncate(gross)) throw new PromotionFault(400, "invalid_promotion_quote");
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(token);
        await Demand(c, tx, actor, input.StoreId, true, token); var now = await Now(c, tx, token);
        var campaign = await Campaign(c, tx, actor.TenantId, code, null, token) ?? throw new PromotionFault(409, "promotion_ineligible");
        if (quoteExpiry <= now || !campaign.Definition.Eligible(input.StoreId, gross, now)) throw new PromotionFault(409, "promotion_ineligible");
        if (campaign.Held + campaign.Redeemed >= campaign.Definition.GlobalLimit) throw new PromotionFault(409, "promotion_quota_exhausted");
        await using (var quota = Cmd(c, tx, "SELECT COALESCE((SELECT Held+Redeemed FROM Promotion.Counters WHERE TenantId=@t AND CampaignId=@id AND CustomerId=@customer),0)", ("@t", actor.TenantId), ("@id", campaign.Id), ("@customer", input.CustomerId)))
            if (Convert.ToInt32(await quota.ExecuteScalarAsync(token)) >= campaign.Definition.PerCustomerLimit) throw new PromotionFault(409, "promotion_customer_limit");
        var discount = campaign.Definition.Discount(gross); if (discount <= 0) throw new PromotionFault(409, "promotion_ineligible");
        var expires = new[] { quoteExpiry, campaign.Definition.EndsAt, now.AddSeconds(campaign.Definition.ReservationSeconds) }.Min();
        await tx.CommitAsync(token); return new(new(campaign.Id, code, campaign.Version, discount), gross, gross - discount, "VND", expires);
    }
    private static async Task<CampaignView?> Campaign(SqlConnection c, SqlTransaction? tx, Guid tenant, string code, int? version, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, "SELECT c.Id,v.Version,v.Definition,q.Held,q.Redeemed FROM Promotion.Campaigns c JOIN Promotion.Versions v ON v.TenantId=c.TenantId AND v.CampaignId=c.Id AND v.Version=COALESCE(@v,c.CurrentVersion) JOIN Promotion.Counters q ON q.TenantId=c.TenantId AND q.CampaignId=c.Id AND q.CustomerId=@global WHERE c.TenantId=@t AND c.Code=@code", ("@t", tenant), ("@code", code), ("@v", (object?)version ?? DBNull.Value), ("@global", Guid.Empty));
        await using var r = await cmd.ExecuteReaderAsync(token); return await r.ReadAsync(token) ? new(r.GetGuid(0), r.GetInt32(1), JsonSerializer.Deserialize<CampaignDefinition>(r.GetString(2), IntegrationMessage.Json)!, r.GetInt32(3), r.GetInt32(4)) : null;
    }
    private static async Task ProjectStore(SqlConnection c, SqlTransaction tx, IntegrationMessage m, CancellationToken token)
    {
        var s = m.Payload.GetProperty("store"); var id = s.GetProperty("id").GetGuid(); var number = s.GetProperty("storeNumber").GetInt32();
        if (id != m.AggregateId || s.GetProperty("tenantId").GetGuid() != m.TenantId || s.GetProperty("version").GetInt64() != m.AggregateVersion || number < 1) throw new InvalidDataException("Store projection mismatch.");
        await Gate(c, tx, m.TenantId, "store:" + id, token);
        await using var cmd = Cmd(c, tx, "IF EXISTS(SELECT 1 FROM Promotion.StoreScopes WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND StoreId=@s AND SourceVersion=@v AND (StoreNumber<>@n OR IsOpen<>@open)) THROW 51000,'Conflicting promotion store scope',1; IF NOT EXISTS(SELECT 1 FROM Promotion.StoreScopes WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND StoreId=@s) INSERT Promotion.StoreScopes VALUES(@t,@s,@n,@open,@v); ELSE UPDATE Promotion.StoreScopes SET StoreNumber=@n,IsOpen=@open,SourceVersion=@v WHERE TenantId=@t AND StoreId=@s AND SourceVersion<@v;", ("@t", m.TenantId), ("@s", id), ("@n", number), ("@open", s.GetProperty("isOpen").GetBoolean()), ("@v", m.AggregateVersion)); await cmd.ExecuteNonQueryAsync(token);
    }
    private static async Task Demand(SqlConnection c, SqlTransaction? tx, PromotionActor actor, Guid store, bool open, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, "SELECT StoreNumber,IsOpen FROM Promotion.StoreScopes WHERE TenantId=@t AND StoreId=@s", ("@t", actor.TenantId), ("@s", store));
        await using var r = await cmd.ExecuteReaderAsync(token);
        if (!await r.ReadAsync(token) || !actor.AllStores && !actor.Stores.Contains(r.GetInt32(0)) || open && !r.GetBoolean(1)) throw new PromotionFault(404, "promotion_store_not_found");
    }
    private static void ValidateActor(PromotionActor actor) { if (actor.TenantId == Guid.Empty || actor.ActorId == Guid.Empty) throw new PromotionFault(403, "promotion_actor_required"); }
    private static string Normalize(string? value)
    { var code = value?.Trim().ToUpperInvariant() ?? ""; if (code.Length is < 3 or > 32 || code.Any(c => !(c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_'))) throw new PromotionFault(400, "invalid_voucher_code"); return code; }
    private static string Json<T>(T value) => JsonSerializer.Serialize(value, IntegrationMessage.Json);
    private static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Json(value))));
    private static async Task Gate(SqlConnection c, SqlTransaction tx, Guid tenant, string key, CancellationToken token)
    { var start = System.Diagnostics.Stopwatch.GetTimestamp(); await using var cmd = Cmd(c, tx, "DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r;", ("@key", $"promotion:{tenant:N}:{key}")); var result = Convert.ToInt32(await cmd.ExecuteScalarAsync(token)); PromotionTelemetry.GateWait.Record(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds); if (result < 0) throw new PromotionFault(503, "promotion_busy"); }
    private static async Task<DateTimeOffset> Now(SqlConnection c, SqlTransaction tx, CancellationToken token)
    { await using var cmd = Cmd(c, tx, "SELECT TODATETIMEOFFSET(SYSUTCDATETIME(),'+00:00')"); return (DateTimeOffset)(await cmd.ExecuteScalarAsync(token))!; }
    private static SqlCommand Cmd(SqlConnection c, SqlTransaction? tx, string sql, params (string Name, object Value)[] values)
    { var cmd = new SqlCommand(sql, c, tx); foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value); return cmd; }
}
