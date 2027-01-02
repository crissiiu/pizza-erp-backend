using System.Data;
using Microsoft.Data.SqlClient;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Notification.Application;
namespace PizzaERP.Notification.Infrastructure;

public sealed partial class NotificationStore
{
    private sealed record Intent(Guid Id, Guid TenantId, Guid OrderId, Guid StoreId, Guid ActorId,
        string Kind, string Channel, int TemplateVersion, string Subject, string Body,
        Guid? DestinationId, string? ProtectedEmail, string State, int Attempts, long Version,
        DateTimeOffset CreatedAt, DateTimeOffset Deadline, DateTimeOffset? NextAttempt,
        Guid? LeaseId, DateTimeOffset? LeaseUntil, string? LastCode, string BusinessKey, Guid? ParentId, int RunAttempts);
    public async Task HandleAsync(SqlConnection c, SqlTransaction tx, IntegrationMessage m, CancellationToken token)
    {
        if (StoreFacts.Contains(m.Type)) { await ProjectStore(c, tx, m, token); return; }
        if (!OrderFacts.Contains(m.Type)) throw new InvalidDataException("Unsupported notification event.");
        var p = m.Payload; var store = p.GetProperty("storeId").GetGuid(); var actor = p.GetProperty("actorId").GetGuid();
        if (store == Guid.Empty || actor == Guid.Empty || p.GetProperty("orderId").GetGuid() != m.AggregateId) throw new InvalidDataException("Invalid notification order reference.");
        await Gate(c, tx, m.TenantId, "order:" + m.AggregateId, token);
        await using (var check = Cmd(c, tx, "IF EXISTS(SELECT 1 FROM Notification.OrderReferences WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND OrderId=@o AND (StoreId<>@s OR ActorId<>@a)) THROW 51000,'Conflicting notification order reference',1; IF NOT EXISTS(SELECT 1 FROM Notification.OrderReferences WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND OrderId=@o) INSERT Notification.OrderReferences VALUES(@t,@o,@s,@a);", ("@t", m.TenantId), ("@o", m.AggregateId), ("@s", store), ("@a", actor))) await check.ExecuteNonQueryAsync(token);
        var now = await Now(c, tx, token); if (m.OccurredAtUtc > now.AddMinutes(5)) throw new InvalidDataException("Future notification event.");
        var preference = await PreferenceFor(c, tx, m.TenantId, actor, token);
        var template = await TemplateFor(c, tx, m.TenantId, m.Type, token);
        foreach (var channel in new[] { "InApp", "Email" })
        {
            var key = $"order:{m.AggregateId:N}:{m.Type}:{channel}";
            await using var exists = Cmd(c, tx, "SELECT 1 FROM Notification.Intents WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND BusinessKey=@key", ("@t", m.TenantId), ("@key", key));
            if (await exists.ExecuteScalarAsync(token) is not null) continue;
            await InsertIntent(c, tx, m.TenantId, m.AggregateId, store, actor, m.Type, channel, key, template,
                preference, m.OccurredAtUtc.AddMinutes(settings.DeliveryTtlMinutes), now, null, token);
        }
    }
    private static async Task<Guid> InsertIntent(SqlConnection c, SqlTransaction tx, Guid tenant, Guid order, Guid store, Guid actor,
        string kind, string channel, string key, TemplateView template, Preference? preference,
        DateTimeOffset deadline, DateTimeOffset now, Guid? parent, CancellationToken token)
    {
        var enabled = channel == "InApp" ? preference?.InApp == true : preference?.Email == true && preference.ProtectedEmail is not null;
        var state = enabled && deadline > now ? "Pending" : "Skipped";
        var code = deadline <= now ? "notification_expired" : enabled ? null : "not_opted_in";
        var id = Guid.NewGuid();
        await using var insert = Cmd(c, tx, """
            INSERT Notification.Intents(Id,TenantId,OrderId,StoreId,ActorId,Kind,Channel,TemplateVersion,Subject,Body,DestinationId,
              ProtectedEmail,State,Attempts,Version,Deadline,NextAttempt,LastCode,BusinessKey,ParentId)
            VALUES(@id,@t,@o,@s,@a,@kind,@channel,@template,@subject,@body,@destination,@email,@state,0,1,@deadline,@now,@code,@key,@parent)
            """, ("@id", id), ("@t", tenant), ("@o", order), ("@s", store), ("@a", actor), ("@kind", kind), ("@channel", channel),
            ("@template", template.Version), ("@subject", NotificationTemplates.Render(template.Subject, order)), ("@body", NotificationTemplates.Render(template.Body, order)),
            ("@destination", Db(channel == "Email" && enabled ? preference?.DestinationId : null)), ("@email", Db(channel == "Email" && enabled ? preference?.ProtectedEmail : null)),
            ("@state", state), ("@deadline", deadline), ("@now", now), ("@code", Db(code)), ("@key", key), ("@parent", Db(parent)));
        await insert.ExecuteNonQueryAsync(token); return id;
    }
    public async Task<IReadOnlyList<DeliveryView>> DeliveriesAsync(NotificationActor actor, int page, CancellationToken token)
    {
        ValidateActor(actor); ValidatePage(page); await using var c = await messages.OpenAsync(token); var ids = new List<Guid>();
        await using (var cmd = Cmd(c, null, "SELECT i.Id FROM Notification.Intents i WHERE i.TenantId=@t AND (@all=1 OR EXISTS(SELECT 1 FROM Notification.StoreScopes s WHERE s.TenantId=i.TenantId AND s.StoreId=i.StoreId AND s.StoreNumber IN(SELECT CONVERT(int,value) FROM OPENJSON(@numbers)))) ORDER BY i.CreatedAt DESC,i.Id OFFSET @offset ROWS FETCH NEXT 50 ROWS ONLY", ("@t", actor.TenantId), ("@all", actor.AllStores), ("@numbers", System.Text.Json.JsonSerializer.Serialize(actor.Stores)), ("@offset", (page - 1) * 50)))
        { await using var r = await cmd.ExecuteReaderAsync(token); while (await r.ReadAsync(token)) ids.Add(r.GetGuid(0)); }
        var result = new List<DeliveryView>(); foreach (var id in ids) if (await IntentFor(c, null, actor.TenantId, id, token) is { } intent) result.Add(View(intent)); return result;
    }
    private static DeliveryView View(Intent i) => new(i.Id, i.OrderId, i.StoreId, i.ActorId, i.Kind, i.Channel, i.State, i.TemplateVersion, i.Attempts, i.CreatedAt, i.Deadline, i.NextAttempt, i.LastCode, i.Version);
    private static async Task<Intent?> IntentFor(SqlConnection c, SqlTransaction? tx, Guid tenant, Guid id, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, "SELECT OrderId,StoreId,ActorId,Kind,Channel,TemplateVersion,Subject,Body,DestinationId,ProtectedEmail,State,Attempts,Version,CreatedAt,Deadline,NextAttempt,LeaseId,LeaseUntil,LastCode,BusinessKey,ParentId,RunAttempts FROM Notification.Intents WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND Id=@id", ("@t", tenant), ("@id", id));
        await using var r = await cmd.ExecuteReaderAsync(token); if (!await r.ReadAsync(token)) return null;
        return new(id, tenant, r.GetGuid(0), r.GetGuid(1), r.GetGuid(2), r.GetString(3), r.GetString(4), r.GetInt32(5), r.GetString(6), r.GetString(7), r.IsDBNull(8) ? null : r.GetGuid(8), r.IsDBNull(9) ? null : r.GetString(9), r.GetString(10), r.GetInt32(11), r.GetInt64(12), r.GetDateTimeOffset(13), r.GetDateTimeOffset(14), r.IsDBNull(15) ? null : r.GetDateTimeOffset(15), r.IsDBNull(16) ? null : r.GetGuid(16), r.IsDBNull(17) ? null : r.GetDateTimeOffset(17), r.IsDBNull(18) ? null : r.GetString(18), r.GetString(19), r.IsDBNull(20) ? null : r.GetGuid(20), r.GetInt32(21));
    }
    private static async Task ProjectStore(SqlConnection c, SqlTransaction tx, IntegrationMessage m, CancellationToken token)
    {
        var s = m.Payload.GetProperty("store"); var id = s.GetProperty("id").GetGuid(); var number = s.GetProperty("storeNumber").GetInt32();
        if (id != m.AggregateId || s.GetProperty("tenantId").GetGuid() != m.TenantId || s.GetProperty("version").GetInt64() != m.AggregateVersion || number < 1) throw new InvalidDataException("Notification store scope mismatch.");
        await Gate(c, tx, m.TenantId, "store:" + id, token);
        await using var cmd = Cmd(c, tx, "IF EXISTS(SELECT 1 FROM Notification.StoreScopes WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND StoreId=@s AND Version=@v AND StoreNumber<>@n) THROW 51000,'Conflicting notification store scope',1; IF NOT EXISTS(SELECT 1 FROM Notification.StoreScopes WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND StoreId=@s) INSERT Notification.StoreScopes VALUES(@t,@s,@n,@v); ELSE UPDATE Notification.StoreScopes SET StoreNumber=@n,Version=@v WHERE TenantId=@t AND StoreId=@s AND Version<@v;", ("@t", m.TenantId), ("@s", id), ("@n", number), ("@v", m.AggregateVersion)); await cmd.ExecuteNonQueryAsync(token);
    }
}
