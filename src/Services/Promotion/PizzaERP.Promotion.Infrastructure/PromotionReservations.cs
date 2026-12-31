using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Promotion.Application;
namespace PizzaERP.Promotion.Infrastructure;

public sealed partial class PromotionStore
{
    private sealed record Reservation(Guid TenantId, Guid OrderId, Guid StoreId, Guid ActorId, Guid CustomerId,
        PromotionOffer Offer, decimal GrossAmount, DateTimeOffset Deadline, string Fingerprint,
        string State, long Version, DateTimeOffset ExpiresAt, string? Reason = null);

    public async Task HandleAsync(SqlConnection c, SqlTransaction tx, IntegrationMessage m, CancellationToken token)
    {
        if (StoreFacts.Contains(m.Type)) { await ProjectStore(c, tx, m, token); return; }
        if (!Commands.Contains(m.Type)) throw new InvalidDataException("Unsupported promotion command.");
        var p = m.Payload; var order = p.GetProperty("orderId").GetGuid(); var store = p.GetProperty("storeId").GetGuid();
        var actor = p.GetProperty("actorId").GetGuid(); var customer = p.GetProperty("customerId").GetGuid();
        var command = p.GetProperty("commandId").GetGuid(); var gross = p.GetProperty("grossAmount").GetDecimal();
        var deadline = p.GetProperty("expiresAt").GetDateTimeOffset();
        var offer = p.GetProperty("promotion").Deserialize<PromotionOffer>(IntegrationMessage.Json) ?? throw new InvalidDataException("Promotion consent required.");
        if (order != m.AggregateId || new[] { order, store, actor, customer, command, offer.CampaignId }.Any(id => id == Guid.Empty)
            || gross <= 1 || gross > 999999999999999999m || gross != decimal.Truncate(gross)
            || offer.Discount <= 0 || offer.Discount >= gross || offer.Discount != decimal.Truncate(offer.Discount)
            || offer.Version < 1 || deadline == default || p.GetProperty("currency").GetString() != "VND") throw new InvalidDataException("Invalid promotion command snapshot.");
        try { offer = offer with { Code = Normalize(offer.Code) }; }
        catch (PromotionFault e) { throw new InvalidDataException("Invalid promotion code.", e); }
        // Every mutation takes order -> campaign -> customer gates in the same order.
        await Gate(c, tx, m.TenantId, "order:" + order, token);
        await Gate(c, tx, m.TenantId, "campaign:" + offer.Code, token);
        await Gate(c, tx, m.TenantId, "quota:" + offer.CampaignId + ":" + customer, token);
        var fingerprint = Hash(new { order, store, actor, customer, offer, gross, deadline });
        var commandHash = Hash(new { m.Type, fingerprint });
        await using (var check = Cmd(c, tx, "SELECT Fingerprint FROM Promotion.Commands WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND CommandId=@id", ("@t", m.TenantId), ("@id", command)))
        {
            if (await check.ExecuteScalarAsync(token) is string saved)
            { if (saved != commandHash) throw new InvalidDataException("Conflicting promotion command identity."); PromotionTelemetry.Duplicates.Add(1); return; }
        }
        var old = await ReservationFor(c, tx, m.TenantId, order, token);
        if (old is not null && old.Fingerprint != fingerprint) throw new InvalidDataException("Conflicting promotion business snapshot.");
        var proposed = new Reservation(m.TenantId, order, store, actor, customer, offer, gross, deadline, fingerprint, "Released", 1, deadline);
        string reply;
        if (m.Type == "ReservePromotion.v1")
        {
            if (old is null)
            {
                var now = await Now(c, tx, token); var campaign = await Campaign(c, tx, m.TenantId, offer.Code, null, token);
                var reason = !settings.Enabled ? "promotion_disabled" : campaign is null || campaign.Id != offer.CampaignId || campaign.Version != offer.Version
                    ? "promotion_quote_changed" : !campaign.Definition.Eligible(store, gross, now) || deadline <= now
                    ? "promotion_ineligible" : campaign.Definition.Discount(gross) != offer.Discount ? "promotion_quote_changed" : null;
                if (reason is null)
                {
                    await using var open = Cmd(c, tx, "SELECT IsOpen FROM Promotion.StoreScopes WHERE TenantId=@t AND StoreId=@s", ("@t", m.TenantId), ("@s", store));
                    if (await open.ExecuteScalarAsync(token) is not true) reason = "promotion_store_closed";
                }
                if (reason is null && campaign!.Held + campaign.Redeemed >= campaign.Definition.GlobalLimit) reason = "promotion_quota_exhausted";
                if (reason is null)
                {
                    await using var quota = Cmd(c, tx, "SELECT COALESCE((SELECT Held+Redeemed FROM Promotion.Counters WHERE TenantId=@t AND CampaignId=@id AND CustomerId=@customer),0)", ("@t", m.TenantId), ("@id", campaign!.Id), ("@customer", customer));
                    if (Convert.ToInt32(await quota.ExecuteScalarAsync(token)) >= campaign.Definition.PerCustomerLimit) reason = "promotion_customer_limit";
                }
                old = proposed with { State = reason is null ? "Held" : "Rejected", Reason = reason,
                    ExpiresAt = reason is null ? new[] { deadline, campaign!.Definition.EndsAt, now.AddSeconds(campaign.Definition.ReservationSeconds) }.Min() : deadline };
                if (reason is null)
                {
                    await using var ensure = Cmd(c, tx, "IF NOT EXISTS(SELECT 1 FROM Promotion.Counters WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND CampaignId=@id AND CustomerId=@customer) INSERT Promotion.Counters VALUES(@t,@id,@customer,0,0)", ("@t", m.TenantId), ("@id", offer.CampaignId), ("@customer", customer)); await ensure.ExecuteNonQueryAsync(token);
                    await MoveQuota(c, tx, old, 1, 0, token);
                }
                await Insert(c, tx, old, m.MessageId, token);
            }
            reply = old.State is "Held" or "Confirmed" ? "PromotionReserved" : "PromotionRejected";
        }
        else if (m.Type == "ConfirmPromotion.v1")
        {
            if (old is null) throw new InvalidOperationException("Promotion reservation not yet applied.");
            if (old.State == "Held" && old.ExpiresAt <= await Now(c, tx, token)) old = await Close(c, tx, old, "Expired", m.MessageId, token);
            if (old.State == "Held")
            {
                await MoveQuota(c, tx, old, -1, 1, token);
                await using var redemption = Cmd(c, tx, "INSERT Promotion.Redemptions(TenantId,OrderId,CampaignId,CustomerId,Discount) VALUES(@t,@o,@campaign,@customer,@discount)", ("@t", old.TenantId), ("@o", order), ("@campaign", old.Offer.CampaignId), ("@customer", old.CustomerId), ("@discount", old.Offer.Discount)); await redemption.ExecuteNonQueryAsync(token);
                old = await Change(c, tx, old, "Confirmed", m.MessageId, token);
            }
            reply = old.State == "Confirmed" ? "PromotionConfirmed" : "PromotionConfirmRejected";
        }
        else
        {
            if (old is null)
            {
                // A cancellation before reserve is a durable fence, not an empty successful no-op.
                old = proposed with { Reason = "cancelled_before_reserve" }; await Insert(c, tx, old, m.MessageId, token);
            }
            else if (old.State == "Held") old = await Close(c, tx, old, "Released", m.MessageId, token);
            reply = old.State == "Confirmed" ? "PromotionReleaseRejected" : "PromotionReleased";
        }
        await Emit(c, tx, old, reply, m, token);
        await using var seen = Cmd(c, tx, "INSERT Promotion.Commands VALUES(@t,@id,@hash)", ("@t", m.TenantId), ("@id", command), ("@hash", commandHash)); await seen.ExecuteNonQueryAsync(token);
    }
    public async Task<bool> ExpireOneAsync(CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token); Guid tenant, order;
        await using (var candidate = Cmd(c, null, "SELECT TOP(1) TenantId,OrderId FROM Promotion.Reservations WHERE State='Held' AND ExpiresAt<=SYSUTCDATETIME() ORDER BY ExpiresAt"))
        { await using var r = await candidate.ExecuteReaderAsync(token); if (!await r.ReadAsync(token)) return false; tenant = r.GetGuid(0); order = r.GetGuid(1); }
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token); await Gate(c, tx, tenant, "order:" + order, token);
        var old = (await ReservationFor(c, tx, tenant, order, token))!;
        await Gate(c, tx, tenant, "campaign:" + old.Offer.Code, token); await Gate(c, tx, tenant, "quota:" + old.Offer.CampaignId + ":" + old.CustomerId, token);
        if (old.State == "Held" && old.ExpiresAt <= await Now(c, tx, token))
        { var expired = await Close(c, tx, old, "Expired", null, token); await Emit(c, tx, expired, "PromotionExpired", null, token); }
        await tx.CommitAsync(token); return true;
    }
    public async Task<(long Held, long Confirmed, long Expired, long OverdueSeconds)> MetricsAsync(CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token); await using var cmd = Cmd(c, null, "SELECT COUNT_BIG(CASE WHEN State='Held' THEN 1 END),COUNT_BIG(CASE WHEN State='Confirmed' THEN 1 END),COUNT_BIG(CASE WHEN State='Expired' THEN 1 END),COALESCE(DATEDIFF_BIG(second,MIN(CASE WHEN State='Held' THEN ExpiresAt END),SYSUTCDATETIME()),0) FROM Promotion.Reservations");
        await using var r = await cmd.ExecuteReaderAsync(token); await r.ReadAsync(token); return (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), Math.Max(0, r.GetInt64(3)));
    }
    private static async Task<Reservation> Close(SqlConnection c, SqlTransaction tx, Reservation old, string state, Guid? message, CancellationToken token)
    { await MoveQuota(c, tx, old, -1, 0, token); return await Change(c, tx, old, state, message, token); }
    private static async Task MoveQuota(SqlConnection c, SqlTransaction tx, Reservation data, int held, int redeemed, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, "UPDATE Promotion.Counters SET Held=Held+@held,Redeemed=Redeemed+@redeemed WHERE TenantId=@t AND CampaignId=@id AND CustomerId IN(@global,@customer)", ("@t", data.TenantId), ("@id", data.Offer.CampaignId), ("@global", Guid.Empty), ("@customer", data.CustomerId), ("@held", held), ("@redeemed", redeemed));
        if (await cmd.ExecuteNonQueryAsync(token) != 2) throw new InvalidOperationException("Promotion quota counters missing.");
    }
    private static async Task Insert(SqlConnection c, SqlTransaction tx, Reservation data, Guid message, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, "INSERT Promotion.Reservations VALUES(@t,@o,@campaign,@customer,@state,@v,@e,@json,@hash)", ("@t", data.TenantId), ("@o", data.OrderId), ("@campaign", data.Offer.CampaignId), ("@customer", data.CustomerId), ("@state", data.State), ("@v", data.Version), ("@e", data.ExpiresAt), ("@json", Json(data)), ("@hash", data.Fingerprint)); await cmd.ExecuteNonQueryAsync(token);
        await AuditReservation(c, tx, data, message, token);
    }
    private static async Task<Reservation> Change(SqlConnection c, SqlTransaction tx, Reservation old, string state, Guid? message, CancellationToken token)
    {
        var next = old with { State = state, Version = old.Version + 1 };
        await using var cmd = Cmd(c, tx, "UPDATE Promotion.Reservations SET State=@state,Version=@v,Document=@json WHERE TenantId=@t AND OrderId=@o AND Version=@old", ("@state", state), ("@v", next.Version), ("@json", Json(next)), ("@t", old.TenantId), ("@o", old.OrderId), ("@old", old.Version));
        if (await cmd.ExecuteNonQueryAsync(token) != 1) throw new InvalidOperationException("Promotion reservation version conflict.");
        await AuditReservation(c, tx, next, message, token); return next;
    }
    private static async Task AuditReservation(SqlConnection c, SqlTransaction tx, Reservation data, Guid? message, CancellationToken token)
    { await using var cmd = Cmd(c, tx, "INSERT Promotion.Transitions(TenantId,OrderId,Version,State,MessageId) VALUES(@t,@o,@v,@state,@message)", ("@t", data.TenantId), ("@o", data.OrderId), ("@v", data.Version), ("@state", data.State), ("@message", (object?)message ?? DBNull.Value)); await cmd.ExecuteNonQueryAsync(token); }
    private static async Task<Reservation?> ReservationFor(SqlConnection c, SqlTransaction tx, Guid tenant, Guid order, CancellationToken token)
    { await using var cmd = Cmd(c, tx, "SELECT Document FROM Promotion.Reservations WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND OrderId=@o", ("@t", tenant), ("@o", order)); return await cmd.ExecuteScalarAsync(token) is string json ? JsonSerializer.Deserialize<Reservation>(json, IntegrationMessage.Json) : null; }
    private static Task Emit(SqlConnection c, SqlTransaction tx, Reservation data, string type, IntegrationMessage? source, CancellationToken token)
        => MessageStore.EnqueueAsync(c, tx, "pizza.promotion.events.v1", IntegrationMessage.Create(type, data.TenantId, data.OrderId, data.Version,
            new { storeId = data.StoreId, actorId = data.ActorId, customerId = data.CustomerId, promotion = data.Offer,
                grossAmount = data.GrossAmount, currency = "VND", expiresAt = data.ExpiresAt, reason = data.Reason }, source?.CorrelationId ?? data.OrderId, source?.MessageId), token);
}
