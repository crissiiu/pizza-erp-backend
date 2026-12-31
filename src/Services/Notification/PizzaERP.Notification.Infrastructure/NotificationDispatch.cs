using System.Data;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Notification.Application;
using PizzaERP.Notification.Domain;
namespace PizzaERP.Notification.Infrastructure;

public sealed partial class NotificationStore
{
    public async Task<DeliveryWork?> ClaimAsync(CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token); Guid tenant, id;
        await using (var candidate = Cmd(c, null, """
            SELECT TOP(1) TenantId,Id FROM Notification.Intents
            WHERE (State IN('Pending','RetryPending') AND (NextAttempt<=SYSUTCDATETIME() OR Deadline<=SYSUTCDATETIME())
              AND ((@dispatch=1 AND (Channel='InApp' OR @email=1)) OR Deadline<=SYSUTCDATETIME()))
              OR (State='Sending' AND LeaseUntil<=SYSUTCDATETIME()) ORDER BY CreatedAt,Id
            """, ("@dispatch", settings.DispatchEnabled), ("@email", settings.EmailDispatchEnabled)))
        { await using var r = await candidate.ExecuteReaderAsync(token); if (!await r.ReadAsync(token)) return null; tenant = r.GetGuid(0); id = r.GetGuid(1); }
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token); await Gate(c, tx, tenant, "intent:" + id, token);
        var intent = (await IntentFor(c, tx, tenant, id, token))!; var now = await Now(c, tx, token);
        if (intent.State == "Sending")
        {
            if (intent.LeaseUntil > now) { await tx.CommitAsync(token); return null; }
            var safe = intent.Channel == "InApp" || settings.ProviderSupportsIdempotency;
            await State(c, tx, intent, safe ? "RetryPending" : "ManualReview", safe ? now : null, "provider_outcome_unknown", token);
            await Attempt(c, tx, intent, "LeaseExpired", "provider_outcome_unknown", token); await tx.CommitAsync(token); return null;
        }
        if (intent.State is not ("Pending" or "RetryPending")) { await tx.CommitAsync(token); return null; }
        if (intent.Deadline <= now)
        { await State(c, tx, intent, "Skipped", null, "notification_expired", token); await Attempt(c, tx, intent, "Expired", "notification_expired", token); await tx.CommitAsync(token); return null; }
        if (intent.NextAttempt > now) { await tx.CommitAsync(token); return null; }
        if (!settings.DispatchEnabled || intent.Channel == "Email" && !settings.EmailDispatchEnabled) { await tx.CommitAsync(token); return null; }
        var preference = await PreferenceFor(c, tx, tenant, intent.ActorId, token);
        var consent = intent.Channel == "InApp" ? preference?.InApp == true : preference?.Email == true && preference.DestinationId == intent.DestinationId && intent.ProtectedEmail is not null;
        if (!consent)
        { await State(c, tx, intent, "Skipped", null, "consent_or_destination_changed", token); await Attempt(c, tx, intent, "Skipped", "consent_or_destination_changed", token); await tx.CommitAsync(token); return null; }
        if (intent.RunAttempts >= settings.MaximumAttempts)
        { await State(c, tx, intent, "DeadLetter", null, "attempts_exhausted", token); await tx.CommitAsync(token); return null; }
        var rate = await RateLimit(c, tx, tenant, intent.Channel, now, token);
        if (rate is { } next)
        { await using var pause = Cmd(c, tx, "UPDATE Notification.Intents SET NextAttempt=@next WHERE TenantId=@t AND Id=@id", ("@next", next), ("@t", tenant), ("@id", id)); await pause.ExecuteNonQueryAsync(token); await tx.CommitAsync(token); return null; }
        var lease = Guid.NewGuid(); var claimed = intent with { Attempts = intent.Attempts + 1, RunAttempts = intent.RunAttempts + 1, LeaseId = lease, LeaseUntil = now.AddSeconds(settings.LeaseSeconds) };
        await using (var claim = Cmd(c, tx, "UPDATE Notification.Intents SET State='Sending',Attempts=Attempts+1,RunAttempts=RunAttempts+1,Version=Version+1,LeaseId=@lease,LeaseUntil=@until,NextAttempt=NULL WHERE TenantId=@t AND Id=@id", ("@lease", lease), ("@until", claimed.LeaseUntil!), ("@t", tenant), ("@id", id))) await claim.ExecuteNonQueryAsync(token);
        await Attempt(c, tx, claimed, "Started", "provider_call_started", token); await tx.CommitAsync(token);
        var work = new DeliveryWork(id, tenant, intent.ActorId, intent.OrderId, intent.Kind, intent.Channel, intent.Subject, intent.Body, null, lease, claimed.Attempts);
        if (intent.Channel == "Email")
        {
            try { work = work with { Email = protector.Unprotect(tenant, intent.ActorId, intent.ProtectedEmail!) }; }
            catch (CryptographicException) { await CompleteAsync(work, new(ProviderDisposition.PermanentFailure, "recipient_unavailable"), token); return null; }
        }
        return work;
    }
    public async Task<bool> StillConsentedAsync(DeliveryWork work, CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token); var intent = await IntentFor(c, null, work.TenantId, work.Id, token);
        if (intent is null || intent.State != "Sending" || intent.LeaseId != work.LeaseId) return false;
        var p = await PreferenceFor(c, null, work.TenantId, work.ActorId, token);
        return work.Channel == "InApp" ? p?.InApp == true : p?.Email == true && p.DestinationId == intent.DestinationId;
    }
    public async Task CompleteAsync(DeliveryWork work, ProviderResult result, CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token); await Gate(c, tx, work.TenantId, "intent:" + work.Id, token);
        var intent = await IntentFor(c, tx, work.TenantId, work.Id, token); if (intent is null || intent.State != "Sending" || intent.LeaseId != work.LeaseId) { await tx.CommitAsync(token); return; }
        var now = await Now(c, tx, token); var code = SafeCode(result.Code); var safeRetry = intent.Channel == "InApp" || settings.ProviderSupportsIdempotency;
        var state = DeliveryPolicy.Complete(result.Disposition, safeRetry, intent.RunAttempts, settings.MaximumAttempts, intent.Deadline <= now);
        DateTimeOffset? next = state == "RetryPending" ? now.AddSeconds(Math.Max(Math.Clamp(result.RetryAfterSeconds ?? 0, 0, 3600), Math.Min(300, Math.Pow(2, Math.Min(intent.RunAttempts, 8))) * (0.8 + Random.Shared.NextDouble() * 0.4))) : null;
        await State(c, tx, intent, state, next, code, token); await Attempt(c, tx, intent, state, code, token);
        if (state is "Delivered" or "Submitted")
            await MessageStore.EnqueueAsync(c, tx, "pizza.notification.events.v1", IntegrationMessage.Create(state == "Delivered" ? "NotificationDelivered.v1" : "NotificationSubmitted.v1", work.TenantId, work.Id, intent.Version + 1,
                new { deliveryId = work.Id, orderId = work.OrderId, actorId = work.ActorId, channel = work.Channel, kind = work.Kind, templateVersion = intent.TemplateVersion }, work.OrderId), token);
        await tx.CommitAsync(token);
    }
    public async Task CancelClaimAsync(DeliveryWork work, CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token); await Gate(c, tx, work.TenantId, "intent:" + work.Id, token);
        var intent = await IntentFor(c, tx, work.TenantId, work.Id, token);
        if (intent is { State: "Sending" } && intent.LeaseId == work.LeaseId)
        { await State(c, tx, intent, "Skipped", null, "consent_or_lease_changed", token); await Attempt(c, tx, intent, "Skipped", "consent_or_lease_changed", token); }
        await tx.CommitAsync(token);
    }
    public async Task<ProviderResult> DeliverInAppAsync(DeliveryWork work, CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token); await Gate(c, tx, work.TenantId, "intent:" + work.Id, token);
        await Gate(c, tx, work.TenantId, "preference:" + work.ActorId, token);
        var intent = await IntentFor(c, tx, work.TenantId, work.Id, token);
        var preference = await PreferenceFor(c, tx, work.TenantId, work.ActorId, token);
        if (intent is null || intent.State != "Sending" || intent.LeaseId != work.LeaseId || preference?.InApp != true)
        { await tx.CommitAsync(token); return new(ProviderDisposition.PermanentFailure, "consent_or_lease_changed"); }
        await using var cmd = Cmd(c, tx, "IF NOT EXISTS(SELECT 1 FROM Notification.InAppMessages WITH(READCOMMITTEDLOCK) WHERE Id=@id) INSERT Notification.InAppMessages(Id,TenantId,ActorId,OrderId,Kind,Subject,Body) VALUES(@id,@t,@a,@o,@kind,@subject,@body)", ("@id", work.Id), ("@t", work.TenantId), ("@a", work.ActorId), ("@o", work.OrderId), ("@kind", work.Kind), ("@subject", work.Subject), ("@body", work.Body)); await cmd.ExecuteNonQueryAsync(token); await tx.CommitAsync(token); return new(ProviderDisposition.Delivered, "inapp_delivered");
    }
    private static async Task State(SqlConnection c, SqlTransaction tx, Intent intent, string state, DateTimeOffset? next, string code, CancellationToken token)
    { await using var cmd = Cmd(c, tx, "UPDATE Notification.Intents SET State=@state,Version=Version+1,LeaseId=NULL,LeaseUntil=NULL,NextAttempt=@next,LastCode=@code WHERE TenantId=@t AND Id=@id", ("@state", state), ("@next", Db(next)), ("@code", code), ("@t", intent.TenantId), ("@id", intent.Id)); await cmd.ExecuteNonQueryAsync(token); }
    private static async Task Attempt(SqlConnection c, SqlTransaction tx, Intent intent, string stage, string code, CancellationToken token)
    { await using var cmd = Cmd(c, tx, "IF NOT EXISTS(SELECT 1 FROM Notification.Attempts WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND DeliveryId=@id AND Attempt=@attempt AND Stage=@stage) INSERT Notification.Attempts(TenantId,DeliveryId,Attempt,Stage,Code,LeaseId) VALUES(@t,@id,@attempt,@stage,@code,@lease)", ("@t", intent.TenantId), ("@id", intent.Id), ("@attempt", intent.Attempts), ("@stage", stage), ("@code", code), ("@lease", Db(intent.LeaseId))); await cmd.ExecuteNonQueryAsync(token); }
    private async Task<DateTimeOffset?> RateLimit(SqlConnection c, SqlTransaction tx, Guid tenant, string channel, DateTimeOffset now, CancellationToken token)
    {
        await Gate(c, tx, Guid.Empty, "rate:" + channel, token); await Gate(c, tx, tenant, "rate:" + channel, token);
        var next = now;
        foreach (var scope in new[] { Guid.Empty, tenant })
        {
            await using var read = Cmd(c, tx, "SELECT NextAllowedAt FROM Notification.DispatchLimits WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND Channel=@channel", ("@t", scope), ("@channel", channel));
            if (await read.ExecuteScalarAsync(token) is DateTimeOffset time && time > next) next = time;
        }
        if (next > now) return next;
        foreach (var scope in new[] { Guid.Empty, tenant })
        {
            var until = now.AddMilliseconds(scope == Guid.Empty ? settings.ProviderIntervalMilliseconds : settings.TenantIntervalMilliseconds);
            await using var save = Cmd(c, tx, "IF EXISTS(SELECT 1 FROM Notification.DispatchLimits WHERE TenantId=@t AND Channel=@channel) UPDATE Notification.DispatchLimits SET NextAllowedAt=@until WHERE TenantId=@t AND Channel=@channel; ELSE INSERT Notification.DispatchLimits VALUES(@t,@channel,@until)", ("@t", scope), ("@channel", channel), ("@until", until)); await save.ExecuteNonQueryAsync(token);
        }
        return null;
    }
    private static string SafeCode(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 64 && value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-' or '.') ? value : "provider_error";
}
