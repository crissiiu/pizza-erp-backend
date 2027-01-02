using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using PizzaERP.Notification.Application;
namespace PizzaERP.Notification.Infrastructure;

public sealed partial class NotificationStore
{
    public Task<DeliveryView> RetryAsync(NotificationActor actor, Guid id, RetryInput input, CancellationToken token)
        => Replay(actor, id, input.CommandId, input.Reason, false, false, token);
    public Task<DeliveryView> ResendAsync(NotificationActor actor, Guid id, ResendInput input, CancellationToken token)
        => Replay(actor, id, input.CommandId, input.Reason, true, input.AcknowledgePossibleDuplicate, token);
    private async Task<DeliveryView> Replay(NotificationActor actor, Guid id, Guid command, string reason, bool resend, bool acknowledgeDuplicate, CancellationToken token)
    {
        ValidateActor(actor);
        if (command == Guid.Empty || string.IsNullOrWhiteSpace(reason) || reason.Trim().Length is < 3 or > 256) throw new NotificationFault(400, "notification_replay_reason_required");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { id, actor.ActorId, reason = reason.Trim(), resend, acknowledgeDuplicate }))));
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        await Gate(c, tx, actor.TenantId, "replay:" + command, token); await Gate(c, tx, actor.TenantId, "intent:" + id, token);
        var old = await IntentFor(c, tx, actor.TenantId, id, token) ?? throw new NotificationFault(404, "notification_delivery_not_found");
        await DemandStore(c, tx, actor, old.StoreId, token);
        await using (var prior = Cmd(c, tx, "SELECT Fingerprint,NewDeliveryId FROM Notification.ReplayAudit WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND CommandId=@command", ("@t", actor.TenantId), ("@command", command)))
        {
            await using var r = await prior.ExecuteReaderAsync(token);
            if (await r.ReadAsync(token))
            {
                if (r.GetString(0) != hash) throw new NotificationFault(409, "notification_replay_idempotency_conflict");
                var savedId = r.IsDBNull(1) ? id : r.GetGuid(1); await r.DisposeAsync(); var saved = (await IntentFor(c, tx, actor.TenantId, savedId, token))!; await tx.CommitAsync(token); return View(saved);
            }
        }
        var preference = await PreferenceFor(c, tx, actor.TenantId, old.ActorId, token);
        var consent = old.Channel == "InApp" ? preference?.InApp == true : preference?.Email == true && preference.ProtectedEmail is not null;
        if (!consent) throw new NotificationFault(409, "notification_recipient_opted_out");
        var now = await Now(c, tx, token); Guid? newId = null;
        if (!resend)
        {
            if (old.State is not ("DeadLetter" or "ManualReview" or "Skipped")) throw new NotificationFault(409, "notification_not_retryable");
            if (old.State == "ManualReview" && old.Channel == "Email" && !settings.ProviderSupportsIdempotency) throw new NotificationFault(409, "provider_outcome_unknown_use_explicit_resend");
            if (old.Deadline <= now) throw new NotificationFault(410, "notification_expired_use_explicit_resend");
            if (old.Channel == "Email" && (old.ProtectedEmail is null || preference!.DestinationId != old.DestinationId)) throw new NotificationFault(409, "destination_changed_use_explicit_resend");
            await using var retry = Cmd(c, tx, "UPDATE Notification.Intents SET State='Pending',RunAttempts=0,Version=Version+1,NextAttempt=@now,LeaseId=NULL,LeaseUntil=NULL,LastCode='operator_retry' WHERE TenantId=@t AND Id=@id", ("@now", now), ("@t", actor.TenantId), ("@id", id)); await retry.ExecuteNonQueryAsync(token);
        }
        else
        {
            if (old.State is "Pending" or "RetryPending" or "Sending") throw new NotificationFault(409, "notification_still_in_progress");
            if (old.State is "Delivered" or "Submitted" or "ManualReview" && !acknowledgeDuplicate) throw new NotificationFault(409, "acknowledge_possible_duplicate");
            newId = await InsertIntent(c, tx, actor.TenantId, old.OrderId, old.StoreId, old.ActorId, old.Kind, old.Channel,
                "resend:" + command.ToString("N"), new(old.Kind, old.TemplateVersion, old.Subject, old.Body), preference, now.AddMinutes(settings.DeliveryTtlMinutes), now, old.Id, token);
        }
        await using (var audit = Cmd(c, tx, "INSERT Notification.ReplayAudit(TenantId,CommandId,Fingerprint,DeliveryId,NewDeliveryId,ActorId,Action,Reason) VALUES(@t,@command,@hash,@id,@new,@a,@action,@reason)", ("@t", actor.TenantId), ("@command", command), ("@hash", hash), ("@id", id), ("@new", Db(newId)), ("@a", actor.ActorId), ("@action", resend ? "Resend" : "Retry"), ("@reason", reason.Trim()))) await audit.ExecuteNonQueryAsync(token);
        var result = (await IntentFor(c, tx, actor.TenantId, newId ?? id, token))!; await tx.CommitAsync(token); return View(result);
    }
    public async Task<int> PurgeRecipientSnapshotsAsync(CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token); await using var cmd = Cmd(c, null, "UPDATE TOP(100) Notification.Intents SET ProtectedEmail=NULL WHERE ProtectedEmail IS NOT NULL AND State IN('Delivered','Submitted','Skipped','DeadLetter','ManualReview') AND Deadline<DATEADD(day,-@days,SYSUTCDATETIME())", ("@days", settings.RetentionDays)); return await cmd.ExecuteNonQueryAsync(token);
    }
}
