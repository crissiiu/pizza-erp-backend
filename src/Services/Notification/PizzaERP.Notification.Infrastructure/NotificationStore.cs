using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Notification.Application;
namespace PizzaERP.Notification.Infrastructure;

public sealed partial class NotificationStore : IMessageHandler
{
    private readonly MessageStore messages;
    private readonly IRecipientProtector protector;
    private readonly NotificationSettings settings;
    public NotificationStore(MessageStore messages, IRecipientProtector protector, NotificationSettings settings)
    {
        if (settings.MaximumAttempts is < 1 or > 20 || settings.DeliveryTtlMinutes is < 1 or > 10080 || settings.LeaseSeconds is < 15 or > 300 || settings.RetentionDays is < 1 or > 3650 || settings.TenantIntervalMilliseconds is < 0 or > 60000 || settings.ProviderIntervalMilliseconds is < 0 or > 60000) throw new InvalidOperationException("Invalid notification delivery settings.");
        this.messages = messages; this.protector = protector; this.settings = settings;
    }
    public static readonly string[] StoreFacts = ["StoreUpdated.v1", "StoreOpened.v1", "StoreClosed.v1"];
    public static readonly string[] OrderFacts = ["OrderConfirmed", "OrderReady", "OrderOutForDelivery", "OrderCompleted", "OrderCancelled"];
    public static void RequireDatabase(string connection, string expected)
    {
        if (!expected.StartsWith("PizzaERP_Notification", StringComparison.Ordinal) || new SqlConnectionStringBuilder(connection).InitialCatalog != expected)
            throw new InvalidOperationException("Explicit separate PizzaERP_Notification database required.");
    }
    public static async Task InitializeAsync(string connection, string expected, CancellationToken token = default)
    {
        RequireDatabase(connection, expected); await new MessageStore(connection).InitializeAsync(token);
        await using var c = new SqlConnection(connection); await c.OpenAsync(token);
        await using var cmd = new SqlCommand("""
            IF SCHEMA_ID('Notification') IS NULL EXEC('CREATE SCHEMA Notification');
            IF OBJECT_ID('Notification.Preferences') IS NULL CREATE TABLE Notification.Preferences(
              TenantId uniqueidentifier NOT NULL,ActorId uniqueidentifier NOT NULL,InApp bit NOT NULL,Email bit NOT NULL,
              ProtectedEmail nvarchar(max) NULL,DestinationId uniqueidentifier NULL,Version bigint NOT NULL,PRIMARY KEY(TenantId,ActorId));
            IF OBJECT_ID('Notification.PreferenceAudit') IS NULL CREATE TABLE Notification.PreferenceAudit(
              TenantId uniqueidentifier NOT NULL,ActorId uniqueidentifier NOT NULL,Version bigint NOT NULL,
              InApp bit NOT NULL,Email bit NOT NULL,DestinationId uniqueidentifier NULL,AtUtc datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),PRIMARY KEY(TenantId,ActorId,Version));
            IF OBJECT_ID('Notification.Templates') IS NULL CREATE TABLE Notification.Templates(
              TenantId uniqueidentifier NOT NULL,Kind varchar(32) NOT NULL,Version int NOT NULL,
              Subject nvarchar(100) NOT NULL,Body nvarchar(1000) NOT NULL,ActorId uniqueidentifier NOT NULL,
              AtUtc datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),PRIMARY KEY(TenantId,Kind,Version));
            IF OBJECT_ID('Notification.Intents') IS NULL CREATE TABLE Notification.Intents(
              Id uniqueidentifier NOT NULL PRIMARY KEY,TenantId uniqueidentifier NOT NULL,OrderId uniqueidentifier NOT NULL,
              StoreId uniqueidentifier NOT NULL,ActorId uniqueidentifier NOT NULL,Kind varchar(32) NOT NULL,Channel varchar(16) NOT NULL,
              TemplateVersion int NOT NULL,Subject nvarchar(100) NOT NULL,Body nvarchar(1000) NOT NULL,
              DestinationId uniqueidentifier NULL,ProtectedEmail nvarchar(max) NULL,State varchar(32) NOT NULL,
              Attempts int NOT NULL,RunAttempts int NOT NULL DEFAULT 0,Version bigint NOT NULL,CreatedAt datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),
              Deadline datetimeoffset NOT NULL,NextAttempt datetimeoffset NULL,LeaseId uniqueidentifier NULL,LeaseUntil datetimeoffset NULL,
              LastCode varchar(64) NULL,BusinessKey varchar(200) NOT NULL,ParentId uniqueidentifier NULL,UNIQUE(TenantId,BusinessKey));
            IF OBJECT_ID('Notification.OrderReferences') IS NULL CREATE TABLE Notification.OrderReferences(
              TenantId uniqueidentifier NOT NULL,OrderId uniqueidentifier NOT NULL,StoreId uniqueidentifier NOT NULL,
              ActorId uniqueidentifier NOT NULL,PRIMARY KEY(TenantId,OrderId));
            IF OBJECT_ID('Notification.DispatchLimits') IS NULL CREATE TABLE Notification.DispatchLimits(
              TenantId uniqueidentifier NOT NULL,Channel varchar(16) NOT NULL,NextAllowedAt datetimeoffset NOT NULL,
              PRIMARY KEY(TenantId,Channel));
            IF OBJECT_ID('Notification.Attempts') IS NULL CREATE TABLE Notification.Attempts(
              TenantId uniqueidentifier NOT NULL,DeliveryId uniqueidentifier NOT NULL,Attempt int NOT NULL,
              Stage varchar(32) NOT NULL,Code varchar(64) NOT NULL,LeaseId uniqueidentifier NULL,
              AtUtc datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),PRIMARY KEY(TenantId,DeliveryId,Attempt,Stage));
            IF OBJECT_ID('Notification.ReplayAudit') IS NULL CREATE TABLE Notification.ReplayAudit(
              TenantId uniqueidentifier NOT NULL,CommandId uniqueidentifier NOT NULL,Fingerprint char(64) NOT NULL,
              DeliveryId uniqueidentifier NOT NULL,NewDeliveryId uniqueidentifier NULL,ActorId uniqueidentifier NOT NULL,
              Action varchar(32) NOT NULL,Reason nvarchar(256) NOT NULL,AtUtc datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),PRIMARY KEY(TenantId,CommandId));
            IF OBJECT_ID('Notification.InAppMessages') IS NULL CREATE TABLE Notification.InAppMessages(
              Id uniqueidentifier NOT NULL PRIMARY KEY,TenantId uniqueidentifier NOT NULL,ActorId uniqueidentifier NOT NULL,
              OrderId uniqueidentifier NOT NULL,Kind varchar(32) NOT NULL,Subject nvarchar(100) NOT NULL,Body nvarchar(1000) NOT NULL,
              DeliveredAt datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME(),ReadAt datetimeoffset NULL);
            IF OBJECT_ID('Notification.StoreScopes') IS NULL CREATE TABLE Notification.StoreScopes(
              TenantId uniqueidentifier NOT NULL,StoreId uniqueidentifier NOT NULL,StoreNumber int NOT NULL,Version bigint NOT NULL,
              PRIMARY KEY(TenantId,StoreId),UNIQUE(TenantId,StoreNumber));
            IF OBJECT_ID('Notification.SchemaVersions') IS NULL CREATE TABLE Notification.SchemaVersions(Version int PRIMARY KEY);
            IF NOT EXISTS(SELECT 1 FROM Notification.SchemaVersions WHERE Version=1) INSERT Notification.SchemaVersions VALUES(1);
            IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('Notification.Intents') AND name='IX_NotificationDispatch')
              CREATE INDEX IX_NotificationDispatch ON Notification.Intents(State,NextAttempt,LeaseUntil) INCLUDE(TenantId,Id,CreatedAt);
            IF DATABASE_PRINCIPAL_ID('pizza_notification_runtime') IS NULL CREATE ROLE pizza_notification_runtime;
            GRANT SELECT,INSERT,UPDATE ON Notification.Preferences TO pizza_notification_runtime;
            GRANT SELECT,INSERT,UPDATE ON Notification.Intents TO pizza_notification_runtime;
            GRANT SELECT,INSERT,UPDATE ON Notification.InAppMessages TO pizza_notification_runtime;
            GRANT SELECT,INSERT,UPDATE ON Notification.StoreScopes TO pizza_notification_runtime;
            GRANT SELECT,INSERT,UPDATE ON Notification.DispatchLimits TO pizza_notification_runtime;
            GRANT SELECT,INSERT ON Notification.Templates TO pizza_notification_runtime;
            GRANT SELECT,INSERT ON Notification.OrderReferences TO pizza_notification_runtime;
            DENY UPDATE,DELETE ON Notification.OrderReferences TO pizza_notification_runtime;
            GRANT SELECT,INSERT ON Notification.PreferenceAudit TO pizza_notification_runtime;
            GRANT SELECT,INSERT ON Notification.Attempts TO pizza_notification_runtime;
            GRANT SELECT,INSERT ON Notification.ReplayAudit TO pizza_notification_runtime;
            DENY UPDATE,DELETE ON Notification.Templates TO pizza_notification_runtime;
            DENY UPDATE,DELETE ON Notification.PreferenceAudit TO pizza_notification_runtime;
            DENY UPDATE,DELETE ON Notification.Attempts TO pizza_notification_runtime;
            DENY UPDATE,DELETE ON Notification.ReplayAudit TO pizza_notification_runtime;
            GRANT SELECT ON Notification.SchemaVersions TO pizza_notification_runtime;
            GRANT SELECT,INSERT ON Messaging.Inbox TO pizza_notification_runtime;
            GRANT SELECT,INSERT,UPDATE ON Messaging.Outbox TO pizza_notification_runtime;
            GRANT SELECT,INSERT,UPDATE ON Messaging.Quarantine TO pizza_notification_runtime;
            """, c); await cmd.ExecuteNonQueryAsync(token);
    }

    private sealed record Preference(bool InApp, bool Email, long Version, string? ProtectedEmail, Guid? DestinationId);
    public async Task<PreferenceView> PreferencesAsync(NotificationActor actor, CancellationToken token)
    {
        ValidateActor(actor); await using var c = await messages.OpenAsync(token); return View(actor, await PreferenceFor(c, null, actor.TenantId, actor.ActorId, token));
    }
    public async Task<PreferenceView> SavePreferencesAsync(NotificationActor actor, PreferenceInput input, CancellationToken token)
    {
        ValidateActor(actor); if (input.ExpectedVersion < 0) throw new NotificationFault(400, "expected_version_required");
        if (input.Email && (!actor.EmailVerified || !System.Net.Mail.MailAddress.TryCreate(actor.Email, out _) || actor.Email?.Length > 254)) throw new NotificationFault(409, "email_verification_required");
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        await Gate(c, tx, actor.TenantId, "preference:" + actor.ActorId, token); var old = await PreferenceFor(c, tx, actor.TenantId, actor.ActorId, token);
        if ((old?.Version ?? 0) != input.ExpectedVersion) throw new NotificationFault(412, "notification_preference_conflict");
        string? encrypted = null; Guid? destination = null;
        if (input.Email)
        {
            var email = actor.Email!.Trim();
            if (old?.ProtectedEmail is { } saved && protector.Unprotect(actor.TenantId, actor.ActorId, saved) == email)
            { encrypted = saved; destination = old.DestinationId; }
            else { encrypted = protector.Protect(actor.TenantId, actor.ActorId, email); destination = Guid.NewGuid(); }
        }
        var next = new Preference(input.InApp, input.Email, (old?.Version ?? 0) + 1, encrypted, destination);
        await using var cmd = Cmd(c, tx, "IF EXISTS(SELECT 1 FROM Notification.Preferences WHERE TenantId=@t AND ActorId=@a) UPDATE Notification.Preferences SET InApp=@inapp,Email=@email,ProtectedEmail=@value,DestinationId=@destination,Version=@v WHERE TenantId=@t AND ActorId=@a; ELSE INSERT Notification.Preferences VALUES(@t,@a,@inapp,@email,@value,@destination,@v); INSERT Notification.PreferenceAudit(TenantId,ActorId,Version,InApp,Email,DestinationId) VALUES(@t,@a,@v,@inapp,@email,@destination);", ("@t", actor.TenantId), ("@a", actor.ActorId), ("@inapp", input.InApp), ("@email", input.Email), ("@value", Db(encrypted)), ("@destination", Db(destination)), ("@v", next.Version)); await cmd.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token); return View(actor, next);
    }
    public async Task<IReadOnlyList<TemplateView>> TemplatesAsync(NotificationActor actor, CancellationToken token)
    {
        ValidateActor(actor); await using var c = await messages.OpenAsync(token); var result = new List<TemplateView>();
        foreach (var kind in NotificationTemplates.Kinds) result.Add(await TemplateFor(c, null, actor.TenantId, kind, token)); return result;
    }
    public async Task<TemplateView> SaveTemplateAsync(NotificationActor actor, TemplateInput input, CancellationToken token)
    {
        ValidateActor(actor); if (!actor.AllStores) throw new NotificationFault(403, "tenant_wide_template_permission_required");
        NotificationTemplates.Validate(input.Kind, input.Subject, input.Body); if (input.ExpectedVersion is < 0 or >= int.MaxValue) throw new NotificationFault(400, "invalid_template_version");
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token); await Gate(c, tx, actor.TenantId, "template:" + input.Kind, token);
        var previous = await TemplateFor(c, tx, actor.TenantId, input.Kind, token); if (previous.Version != input.ExpectedVersion) throw new NotificationFault(412, "notification_template_conflict");
        var next = new TemplateView(input.Kind, previous.Version + 1, input.Subject, input.Body);
        await using var cmd = Cmd(c, tx, "INSERT Notification.Templates(TenantId,Kind,Version,Subject,Body,ActorId) VALUES(@t,@kind,@v,@subject,@body,@a)", ("@t", actor.TenantId), ("@kind", next.Kind), ("@v", next.Version), ("@subject", next.Subject), ("@body", next.Body), ("@a", actor.ActorId)); await cmd.ExecuteNonQueryAsync(token); await tx.CommitAsync(token); return next;
    }
    public async Task<IReadOnlyList<InboxNotification>> InboxAsync(NotificationActor actor, int page, CancellationToken token)
    {
        ValidateActor(actor); ValidatePage(page); await using var c = await messages.OpenAsync(token);
        await using var cmd = Cmd(c, null, "SELECT Id,OrderId,Kind,Subject,Body,DeliveredAt,ReadAt FROM Notification.InAppMessages WHERE TenantId=@t AND ActorId=@a ORDER BY DeliveredAt DESC,Id OFFSET @offset ROWS FETCH NEXT 50 ROWS ONLY", ("@t", actor.TenantId), ("@a", actor.ActorId), ("@offset", (page - 1) * 50));
        var result = new List<InboxNotification>(); await using var r = await cmd.ExecuteReaderAsync(token); while (await r.ReadAsync(token)) result.Add(new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetDateTimeOffset(5), r.IsDBNull(6) ? null : r.GetDateTimeOffset(6))); return result;
    }
    public async Task MarkReadAsync(NotificationActor actor, Guid id, CancellationToken token)
    {
        ValidateActor(actor); await using var c = await messages.OpenAsync(token); await using var cmd = Cmd(c, null, "UPDATE Notification.InAppMessages SET ReadAt=COALESCE(ReadAt,SYSUTCDATETIME()) WHERE TenantId=@t AND ActorId=@a AND Id=@id", ("@t", actor.TenantId), ("@a", actor.ActorId), ("@id", id)); if (await cmd.ExecuteNonQueryAsync(token) != 1) throw new NotificationFault(404, "notification_not_found");
    }

    private PreferenceView View(NotificationActor actor, Preference? value)
    {
        string? mask = null;
        if (value?.ProtectedEmail is { } encrypted)
        { var email = protector.Unprotect(actor.TenantId, actor.ActorId, encrypted); var at = email.LastIndexOf('@'); mask = at > 0 ? email[..1] + "***" + email[at..] : "***"; }
        return new(value?.InApp ?? false, value?.Email ?? false, value?.Version ?? 0, mask, actor.EmailVerified);
    }
    private static async Task<Preference?> PreferenceFor(SqlConnection c, SqlTransaction? tx, Guid tenant, Guid actor, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, "SELECT InApp,Email,Version,ProtectedEmail,DestinationId FROM Notification.Preferences WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND ActorId=@a", ("@t", tenant), ("@a", actor)); await using var r = await cmd.ExecuteReaderAsync(token);
        return await r.ReadAsync(token) ? new(r.GetBoolean(0), r.GetBoolean(1), r.GetInt64(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetGuid(4)) : null;
    }
    private static async Task<TemplateView> TemplateFor(SqlConnection c, SqlTransaction? tx, Guid tenant, string kind, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, "SELECT TOP(1) Version,Subject,Body FROM Notification.Templates WHERE TenantId=@t AND Kind=@kind ORDER BY Version DESC", ("@t", tenant), ("@kind", kind)); await using var r = await cmd.ExecuteReaderAsync(token);
        return await r.ReadAsync(token) ? new(kind, r.GetInt32(0), r.GetString(1), r.GetString(2)) : NotificationTemplates.BuiltIn(kind);
    }
    private static async Task DemandStore(SqlConnection c, SqlTransaction? tx, NotificationActor actor, Guid store, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, "SELECT StoreNumber FROM Notification.StoreScopes WHERE TenantId=@t AND StoreId=@s", ("@t", actor.TenantId), ("@s", store));
        if (await cmd.ExecuteScalarAsync(token) is not int number || !actor.AllStores && !actor.Stores.Contains(number)) throw new NotificationFault(404, "notification_delivery_not_found");
    }
    private static void ValidateActor(NotificationActor actor) { if (actor.TenantId == Guid.Empty || actor.ActorId == Guid.Empty) throw new NotificationFault(403, "notification_actor_required"); }
    private static void ValidatePage(int page) { if (page is < 1 or > 10000000) throw new NotificationFault(400, "invalid_page"); }
    private static async Task Gate(SqlConnection c, SqlTransaction tx, Guid tenant, string key, CancellationToken token)
    { await using var cmd = Cmd(c, tx, "DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r;", ("@key", $"notification:{tenant:N}:{key}")); if (Convert.ToInt32(await cmd.ExecuteScalarAsync(token)) < 0) throw new NotificationFault(503, "notification_busy"); }
    private static async Task<DateTimeOffset> Now(SqlConnection c, SqlTransaction tx, CancellationToken token)
    { await using var cmd = Cmd(c, tx, "SELECT TODATETIMEOFFSET(SYSUTCDATETIME(),'+00:00')"); return (DateTimeOffset)(await cmd.ExecuteScalarAsync(token))!; }
    private static object Db(object? value) => value ?? DBNull.Value;
    private static SqlCommand Cmd(SqlConnection c, SqlTransaction? tx, string sql, params (string Name, object Value)[] values)
    { var cmd = new SqlCommand(sql, c, tx); foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value); return cmd; }
}
