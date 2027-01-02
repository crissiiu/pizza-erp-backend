using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Reporting.Application;
using PizzaERP.Reporting.Domain;
namespace PizzaERP.Reporting.Infrastructure;

public sealed partial class ReportingStore(MessageStore messages, ReportingSettings settings)
{
    public static void RequireDatabase(string connection, string expected)
    {
        if (!expected.StartsWith("PizzaERP_Reporting", StringComparison.Ordinal) || new SqlConnectionStringBuilder(connection).InitialCatalog != expected) throw new InvalidOperationException("Explicit separate Reporting database required");
    }
    public static async Task InitializeAsync(string connection, string expected, CancellationToken token = default)
    {
        RequireDatabase(connection, expected); await new MessageStore(connection).InitializeAsync(token);
        await using var c = new SqlConnection(connection); await c.OpenAsync(token);
        // Explicit owner-database initialization only; runtime roles never alter isolation settings.
        await using (var isolation = new SqlCommand("ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON", c)) await isolation.ExecuteNonQueryAsync(token);
        await using var cmd = new SqlCommand("""
            IF SCHEMA_ID('Reporting') IS NULL EXEC('CREATE SCHEMA Reporting');
            IF OBJECT_ID('Reporting.Generations') IS NULL CREATE TABLE Reporting.Generations(
              TenantId uniqueidentifier NOT NULL,Id uniqueidentifier NOT NULL,State varchar(16) NOT NULL,
              PreviousId uniqueidentifier NULL,ActorId uniqueidentifier NOT NULL,Fingerprint char(64) NOT NULL,
              CreatedAt datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),Version bigint NOT NULL,PRIMARY KEY(TenantId,Id));
            IF OBJECT_ID('Reporting.Active') IS NULL CREATE TABLE Reporting.Active(TenantId uniqueidentifier PRIMARY KEY,GenerationId uniqueidentifier NOT NULL);
            IF OBJECT_ID('Reporting.Facts') IS NULL CREATE TABLE Reporting.Facts(
              TenantId uniqueidentifier NOT NULL,GenerationId uniqueidentifier NOT NULL,Source varchar(16) NOT NULL,
              FactKey varchar(200) NOT NULL,Fingerprint char(64) NOT NULL,Metric varchar(40) NOT NULL,Unit varchar(8) NOT NULL,
              Value decimal(28,4) NOT NULL,StoreId uniqueidentifier NULL,ReferenceId uniqueidentifier NOT NULL,
              Dimension varchar(40) NOT NULL,OccurredAt datetimeoffset NOT NULL,Document nvarchar(max) NOT NULL,
              PRIMARY KEY(TenantId,GenerationId,Source,FactKey));
            IF OBJECT_ID('Reporting.LiveJournal') IS NULL CREATE TABLE Reporting.LiveJournal(
              TenantId uniqueidentifier NOT NULL,Source varchar(16) NOT NULL,FactKey varchar(200) NOT NULL,
              Fingerprint char(64) NOT NULL,Document nvarchar(max) NOT NULL,ReceivedAt datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),
              PRIMARY KEY(TenantId,Source,FactKey));
            IF OBJECT_ID('Reporting.ExpectedFacts') IS NULL CREATE TABLE Reporting.ExpectedFacts(
              TenantId uniqueidentifier NOT NULL,GenerationId uniqueidentifier NOT NULL,Source varchar(16) NOT NULL,
              FactKey varchar(200) NOT NULL,Fingerprint char(64) NOT NULL,PRIMARY KEY(TenantId,GenerationId,Source,FactKey));
            IF OBJECT_ID('Reporting.Sources') IS NULL CREATE TABLE Reporting.Sources(
              TenantId uniqueidentifier NOT NULL,GenerationId uniqueidentifier NOT NULL,Source varchar(16) NOT NULL,
              Epoch uniqueidentifier NULL,Cutoff bigint NULL,NextSequence bigint NOT NULL DEFAULT 0,
              Complete bit NOT NULL DEFAULT 0,HistoryVerified bit NOT NULL DEFAULT 0,CapturedAt datetimeoffset NULL,RequestedAt datetimeoffset NULL,
              Error varchar(64) NULL,PRIMARY KEY(TenantId,GenerationId,Source));
            IF OBJECT_ID('Reporting.Audit') IS NULL CREATE TABLE Reporting.Audit(
              TenantId uniqueidentifier NOT NULL,CommandId uniqueidentifier NOT NULL,Fingerprint char(64) NOT NULL,
              GenerationId uniqueidentifier NOT NULL,ActorId uniqueidentifier NOT NULL,Action varchar(20) NOT NULL,
              Reason nvarchar(256) NOT NULL,AtUtc datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),PRIMARY KEY(TenantId,CommandId));
            IF OBJECT_ID('Reporting.StoreScopes') IS NULL CREATE TABLE Reporting.StoreScopes(
              TenantId uniqueidentifier NOT NULL,StoreId uniqueidentifier NOT NULL,StoreNumber int NOT NULL,Version bigint NOT NULL,
              TimeZone nvarchar(100) NOT NULL,PRIMARY KEY(TenantId,StoreId),UNIQUE(TenantId,StoreNumber));
            IF OBJECT_ID('Reporting.OrderStores') IS NULL CREATE TABLE Reporting.OrderStores(
              TenantId uniqueidentifier NOT NULL,GenerationId uniqueidentifier NOT NULL,OrderId uniqueidentifier NOT NULL,
              StoreId uniqueidentifier NOT NULL,PRIMARY KEY(TenantId,GenerationId,OrderId));
            IF OBJECT_ID('Reporting.SchemaVersions') IS NULL CREATE TABLE Reporting.SchemaVersions(Version int PRIMARY KEY);
            IF NOT EXISTS(SELECT 1 FROM Reporting.SchemaVersions WHERE Version=1) INSERT Reporting.SchemaVersions VALUES(1);
            IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('Reporting.Facts') AND name='IX_ReportingWindow')
              CREATE INDEX IX_ReportingWindow ON Reporting.Facts(TenantId,GenerationId,OccurredAt) INCLUDE(StoreId,Metric,Unit,Value,Dimension,ReferenceId);
            IF DATABASE_PRINCIPAL_ID('pizza_reporting_runtime') IS NULL CREATE ROLE pizza_reporting_runtime;
            GRANT SELECT,INSERT,UPDATE ON Reporting.Generations TO pizza_reporting_runtime;
            GRANT SELECT,INSERT,UPDATE ON Reporting.Active TO pizza_reporting_runtime;
            GRANT SELECT,INSERT,UPDATE ON Reporting.Sources TO pizza_reporting_runtime;
            GRANT SELECT,INSERT,UPDATE ON Reporting.StoreScopes TO pizza_reporting_runtime;
            GRANT SELECT,INSERT ON Reporting.Facts TO pizza_reporting_runtime;
            GRANT SELECT,INSERT ON Reporting.LiveJournal TO pizza_reporting_runtime;
            GRANT SELECT,INSERT ON Reporting.ExpectedFacts TO pizza_reporting_runtime;
            GRANT SELECT,INSERT ON Reporting.OrderStores TO pizza_reporting_runtime;
            GRANT SELECT,INSERT ON Reporting.Audit TO pizza_reporting_runtime;
            DENY UPDATE,DELETE ON Reporting.Facts TO pizza_reporting_runtime;
            DENY UPDATE,DELETE ON Reporting.LiveJournal TO pizza_reporting_runtime;
            DENY UPDATE,DELETE ON Reporting.ExpectedFacts TO pizza_reporting_runtime;
            DENY UPDATE,DELETE ON Reporting.OrderStores TO pizza_reporting_runtime;
            DENY UPDATE,DELETE ON Reporting.Audit TO pizza_reporting_runtime;
            GRANT SELECT ON Reporting.SchemaVersions TO pizza_reporting_runtime;
            GRANT SELECT,INSERT ON Messaging.Inbox TO pizza_reporting_runtime;
            GRANT SELECT,INSERT,UPDATE ON Messaging.Outbox TO pizza_reporting_runtime;
            GRANT SELECT,INSERT,UPDATE ON Messaging.Quarantine TO pizza_reporting_runtime;
            """, c); await cmd.ExecuteNonQueryAsync(token);
    }
    private void Demand(ReportingActor actor, bool admin = false)
    {
        if (!settings.Enabled) throw new ReportingFault(503, "reporting_disabled");
        if (actor.TenantId == Guid.Empty || actor.ActorId == Guid.Empty || admin && !actor.AllStores) throw new ReportingFault(403, "tenant_wide_reporting_permission_required");
    }
    private static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, IntegrationMessage.Json))));
    private static object Db(object? value) => value ?? DBNull.Value;
    private static SqlCommand Cmd(SqlConnection c, SqlTransaction? tx, string sql, params (string, object)[] args)
    { var cmd = new SqlCommand(sql, c, tx); foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value); return cmd; }
    private static async Task Gate(SqlConnection c, SqlTransaction tx, Guid tenant, CancellationToken token)
    { await using var cmd = Cmd(c, tx, "DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r", ("@key", "reporting:" + tenant.ToString("N"))); if (Convert.ToInt32(await cmd.ExecuteScalarAsync(token)) < 0) throw new ReportingFault(503, "reporting_busy"); }
    private static async Task<Guid?> Active(SqlConnection c, SqlTransaction? tx, Guid tenant, CancellationToken token)
    { await using var cmd = Cmd(c, tx, "SELECT GenerationId FROM Reporting.Active WHERE TenantId=@t", ("@t", tenant)); return await cmd.ExecuteScalarAsync(token) is Guid id ? id : null; }
    private static async Task AddFact(SqlConnection c, SqlTransaction tx, Guid tenant, Guid generation, string source, ReportFact fact, CancellationToken token)
    {
        var hash = Hash(fact); var json = JsonSerializer.Serialize(fact, IntegrationMessage.Json);
        await using var cmd = Cmd(c, tx, """
            IF EXISTS(SELECT 1 FROM Reporting.Facts WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND GenerationId=@g AND Source=@s AND FactKey=@key AND Fingerprint<>@hash)
              THROW 51000,'Conflicting reporting business effect',1;
            IF NOT EXISTS(SELECT 1 FROM Reporting.Facts WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND GenerationId=@g AND Source=@s AND FactKey=@key)
              INSERT Reporting.Facts VALUES(@t,@g,@s,@key,@hash,@metric,@unit,@value,@store,@reference,@dimension,@at,@document);
            """, ("@t", tenant), ("@g", generation), ("@s", source), ("@key", fact.Key), ("@hash", hash), ("@metric", fact.Metric), ("@unit", fact.Unit), ("@value", fact.Value), ("@store", Db(fact.StoreId)), ("@reference", fact.ReferenceId), ("@dimension", fact.Dimension), ("@at", fact.OccurredAt), ("@document", json));
        await cmd.ExecuteNonQueryAsync(token);
        if (source == "ordering" && fact.StoreId is { } store)
        {
            await using var reference = Cmd(c, tx, "IF EXISTS(SELECT 1 FROM Reporting.OrderStores WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND GenerationId=@g AND OrderId=@o AND StoreId<>@store) THROW 51000,'Conflicting reporting order scope',1; IF NOT EXISTS(SELECT 1 FROM Reporting.OrderStores WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND GenerationId=@g AND OrderId=@o) INSERT Reporting.OrderStores VALUES(@t,@g,@o,@store)", ("@t", tenant), ("@g", generation), ("@o", fact.ReferenceId), ("@store", store)); await reference.ExecuteNonQueryAsync(token);
        }
    }
    public async Task HandleAsync(string source, SqlConnection c, SqlTransaction tx, IntegrationMessage m, CancellationToken token)
    {
        await Gate(c, tx, m.TenantId, token);
        if (source == "store") { await StoreScope(c, tx, m, token); return; }
        var facts = FactNormalizer.Normalize(source, m);
        ReportingTelemetry.Event(source, m.OccurredAtUtc);
        var generations = new List<Guid>(); await using (var list = Cmd(c, tx, "SELECT Id FROM Reporting.Generations WHERE TenantId=@t AND State IN('Active','Building','Reconciled')", ("@t", m.TenantId)))
        { await using var r = await list.ExecuteReaderAsync(token); while (await r.ReadAsync(token)) generations.Add(r.GetGuid(0)); }
        foreach (var fact in facts)
        {
            var hash = Hash(fact);
            await using (var journal = Cmd(c, tx, "IF EXISTS(SELECT 1 FROM Reporting.LiveJournal WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND Source=@s AND FactKey=@key AND Fingerprint<>@hash) THROW 51000,'Conflicting reporting live effect',1; IF NOT EXISTS(SELECT 1 FROM Reporting.LiveJournal WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND Source=@s AND FactKey=@key) INSERT Reporting.LiveJournal(TenantId,Source,FactKey,Fingerprint,Document) VALUES(@t,@s,@key,@hash,@j)", ("@t", m.TenantId), ("@s", source), ("@key", fact.Key), ("@hash", hash), ("@j", JsonSerializer.Serialize(fact, IntegrationMessage.Json)))) await journal.ExecuteNonQueryAsync(token);
            foreach (var generation in generations) await AddFact(c, tx, m.TenantId, generation, source, fact, token);
        }
    }
    public async Task ImportScopesAsync(ReportingActor actor, IReadOnlyList<ReportingStoreScope> scopes, CancellationToken token)
    {
        Demand(actor, true);
        if (scopes.Count > 5000 || scopes.Any(s => s.TenantId != actor.TenantId || s.Id == Guid.Empty || s.StoreNumber < 1 || s.Version < 1)
            || scopes.Select(s => s.Id).Distinct().Count() != scopes.Count || scopes.Select(s => s.StoreNumber).Distinct().Count() != scopes.Count) throw new ReportingFault(409, "invalid_reporting_store_snapshot");
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token); await Gate(c, tx, actor.TenantId, token);
        foreach (var s in scopes)
        {
            var m = IntegrationMessage.Create("StoreUpdated.v1", actor.TenantId, s.Id, s.Version, new { store = new { id = s.Id, tenantId = s.TenantId, storeNumber = s.StoreNumber, version = s.Version, definition = new { timeZoneId = s.TimeZoneId } } });
            await StoreScope(c, tx, m, token);
        }
        await tx.CommitAsync(token);
    }
    private static async Task StoreScope(SqlConnection c, SqlTransaction tx, IntegrationMessage m, CancellationToken token)
    {
        if (m.Type is not ("StoreUpdated.v1" or "StoreOpened.v1" or "StoreClosed.v1")) throw new InvalidDataException("Unknown reporting store fact");
        var s = m.Payload.GetProperty("store"); var id = s.GetProperty("id").GetGuid(); var number = s.GetProperty("storeNumber").GetInt32();
        var zone = s.GetProperty("definition").GetProperty("timeZoneId").GetString()!; ReportCalendar.Zone(zone);
        if (id != m.AggregateId || s.GetProperty("tenantId").GetGuid() != m.TenantId || s.GetProperty("version").GetInt64() != m.AggregateVersion || number < 1) throw new InvalidDataException("Invalid reporting store scope");
        await using var cmd = Cmd(c, tx, "IF EXISTS(SELECT 1 FROM Reporting.StoreScopes WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND StoreId=@id AND Version=@v AND (StoreNumber<>@n OR TimeZone<>@zone)) THROW 51000,'Conflicting reporting store scope',1; IF NOT EXISTS(SELECT 1 FROM Reporting.StoreScopes WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND StoreId=@id) INSERT Reporting.StoreScopes VALUES(@t,@id,@n,@v,@zone); ELSE UPDATE Reporting.StoreScopes SET StoreNumber=@n,Version=@v,TimeZone=@zone WHERE TenantId=@t AND StoreId=@id AND Version<@v", ("@t", m.TenantId), ("@id", id), ("@n", number), ("@v", m.AggregateVersion), ("@zone", zone)); await cmd.ExecuteNonQueryAsync(token);
    }
}

public sealed class ReportingHandler(ReportingStore store, string source) : IMessageHandler
{ public Task HandleAsync(SqlConnection c, SqlTransaction tx, IntegrationMessage m, CancellationToken token) => store.HandleAsync(source, c, tx, m, token); }
