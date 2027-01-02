using System.Text.Json;
using Microsoft.Data.SqlClient;
using PizzaERP.Reporting.Application;
using PizzaERP.Reporting.Domain;
namespace PizzaERP.Reporting.Infrastructure;

public sealed partial class ReportingStore
{
    public async Task<ReportView> QueryAsync(ReportingActor actor, DateOnly from, DateOnly to, Guid? store,
        string? timeZone, int page, CancellationToken token)
    {
        Demand(actor); if (page is < 1 or > 200 || store == Guid.Empty) throw new ReportingFault(400, "invalid_report_filter");
        await using var c = await messages.OpenAsync(token);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(System.Data.IsolationLevel.Snapshot, token);
        var generation = await Active(c, tx, actor.TenantId, token) ?? throw new ReportingFault(503, "reporting_bootstrap_required");
        var zoneName = timeZone ?? settings.BusinessTimeZone;
        if (store is { } selected)
        {
            await using var scope = Cmd(c, tx, "SELECT StoreNumber,TimeZone FROM Reporting.StoreScopes WHERE TenantId=@t AND StoreId=@s", ("@t", actor.TenantId), ("@s", selected));
            await using var r = await scope.ExecuteReaderAsync(token);
            if (!await r.ReadAsync(token) || !actor.AllStores && !actor.Stores.Contains(r.GetInt32(0))) throw new ReportingFault(404, "report_store_not_found");
            if (timeZone is null) zoneName = r.GetString(1);
        }
        var zone = ReportCalendar.Zone(zoneName); var window = ReportCalendar.Window(from, to, zone);
        var facts = new List<(ReportFact Fact, Guid? Store)>();
        var sql = """
            SELECT TOP(10001) f.FactKey,f.Metric,f.Unit,f.Value,COALESCE(f.StoreId,o.StoreId),f.ReferenceId,f.Dimension,f.OccurredAt
            FROM Reporting.Facts f
            LEFT JOIN Reporting.OrderStores o ON f.Source='payment' AND o.TenantId=f.TenantId AND o.GenerationId=f.GenerationId AND o.OrderId=f.ReferenceId
            WHERE f.TenantId=@t AND f.GenerationId=@g AND f.OccurredAt>=@from AND f.OccurredAt<@until
              AND (@store IS NULL OR COALESCE(f.StoreId,o.StoreId)=@store)
              AND (@all=1 OR EXISTS(SELECT 1 FROM Reporting.StoreScopes s WHERE s.TenantId=@t AND s.StoreId=COALESCE(f.StoreId,o.StoreId)
                AND s.StoreNumber IN(SELECT CONVERT(int,value) FROM OPENJSON(@numbers))))
            ORDER BY f.OccurredAt,f.Source,f.FactKey
            """;
        await using (var cmd = Cmd(c, tx, sql, ("@t", actor.TenantId), ("@g", generation), ("@from", window.From), ("@until", window.Until), ("@store", Db(store)), ("@all", actor.AllStores), ("@numbers", JsonSerializer.Serialize(actor.Stores))))
        { await using var r = await cmd.ExecuteReaderAsync(token); while (await r.ReadAsync(token)) { var s = r.IsDBNull(4) ? (Guid?)null : r.GetGuid(4); facts.Add((new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetDecimal(3), s, r.GetGuid(5), r.GetString(6), r.GetDateTimeOffset(7)), s)); } }
        if (facts.Count > 10000) throw new ReportingFault(422, "report_window_too_large_narrow_dates_or_store");
        var rows = facts.GroupBy(f => new { Day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(f.Fact.OccurredAt, zone).Date), f.Store, f.Fact.Metric, f.Fact.Unit, f.Fact.Dimension })
            .Select(g => new ReportRow(g.Key.Day, g.Key.Store, g.Key.Metric, g.Key.Unit, g.Key.Dimension, g.Sum(v => v.Fact.Value), g.LongCount())).ToList();
        foreach (var group in rows.Where(r => r.Metric is "cash_collected" or "online_captured" or "refunded").GroupBy(r => new { r.Day, r.StoreId, r.Unit }).ToArray())
            rows.Add(new(group.Key.Day, group.Key.StoreId, "net_collected", group.Key.Unit, "", group.Sum(r => r.Metric == "refunded" ? -r.Total : r.Total), group.Sum(r => r.Count)));
        // Refunds do not reopen a COD receivable. Collection before a delayed completion also cannot create a negative receivable.
        var outstandingSql = sql.Replace("SELECT TOP(10001) f.FactKey,f.Metric", "SELECT TOP(10001) f.FactKey,'cod_outstanding'")
            .Replace("ORDER BY f.OccurredAt,f.Source,f.FactKey", "AND f.Metric='cod_due' AND NOT EXISTS(SELECT 1 FROM Reporting.Facts p WHERE p.TenantId=f.TenantId AND p.GenerationId=f.GenerationId AND p.ReferenceId=f.ReferenceId AND p.Metric='cash_collected') ORDER BY f.OccurredAt,f.Source,f.FactKey");
        var due = new List<ReportFact>();
        await using (var cmd = Cmd(c, tx, outstandingSql, ("@t", actor.TenantId), ("@g", generation), ("@from", window.From), ("@until", window.Until), ("@store", Db(store)), ("@all", actor.AllStores), ("@numbers", JsonSerializer.Serialize(actor.Stores))))
        { await using var r = await cmd.ExecuteReaderAsync(token); while (await r.ReadAsync(token)) due.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetDecimal(3), r.IsDBNull(4) ? null : r.GetGuid(4), r.GetGuid(5), r.GetString(6), r.GetDateTimeOffset(7))); }
        if (due.Count > 10000) throw new ReportingFault(422, "report_window_too_large_narrow_dates_or_store");
        rows.AddRange(due.GroupBy(f => new { Day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(f.OccurredAt, zone).Date), f.StoreId, f.Unit }).Select(g => new ReportRow(g.Key.Day, g.Key.StoreId, "cod_outstanding", g.Key.Unit, "", g.Sum(f => f.Value), g.LongCount())));
        var progress = await Progress(c, tx, actor.TenantId, generation, token);
        var freshness = progress.Any(s => !s.HistoryVerified || !s.Complete || s.CapturedAt is null || s.Error is not null || s.Mismatches > 0) ? "Unverified"
            : progress.Any(s => DateTimeOffset.UtcNow - s.CapturedAt > TimeSpan.FromSeconds(Math.Clamp(settings.FreshnessSeconds, 1, 3600))) ? "Stale" : "SnapshotVerified";
        await using (var quarantine = Cmd(c, tx, "SELECT COUNT_BIG(*) FROM Messaging.Quarantine WHERE MessageKey LIKE @prefix OR JSON_VALUE(CASE WHEN ISJSON(Envelope)=1 THEN Envelope ELSE '{}' END,'$.tenantId')=CONVERT(nvarchar(36),@t)", ("@prefix", actor.TenantId.ToString("N") + ":%"), ("@t", actor.TenantId)))
            if (Convert.ToInt64(await quarantine.ExecuteScalarAsync(token)) > 0) freshness = "NeedsReview";
        int? extras = null;
        if (actor.AllStores)
        {
            await using var extra = Cmd(c, tx, "SELECT COUNT(*) FROM Reporting.Facts f WHERE f.TenantId=@t AND f.GenerationId=@g AND NOT EXISTS(SELECT 1 FROM Reporting.ExpectedFacts e WHERE e.TenantId=f.TenantId AND e.GenerationId=f.GenerationId AND e.Source=f.Source AND e.FactKey=f.FactKey)", ("@t", actor.TenantId), ("@g", generation)); extras = Convert.ToInt32(await extra.ExecuteScalarAsync(token));
        }
        else progress = progress.Select(s => s with { Epoch = null, Cutoff = null, Next = 0, Facts = 0, Mismatches = 0 }).ToArray();
        await tx.CommitAsync(token);
        return new(generation, zone.Id, from, to, page, rows.OrderBy(r => r.Day).ThenBy(r => r.StoreId).ThenBy(r => r.Metric).ThenBy(r => r.Unit).ThenBy(r => r.Dimension).Skip((page - 1) * 50).Take(50).ToArray(), progress, freshness, extras);
    }

    public async Task<IReadOnlyList<object>> StoresAsync(ReportingActor actor, CancellationToken token)
    {
        Demand(actor); await using var c = await messages.OpenAsync(token); await using var cmd = Cmd(c, null, "SELECT StoreId,StoreNumber,TimeZone FROM Reporting.StoreScopes WHERE TenantId=@t AND (@all=1 OR StoreNumber IN(SELECT CONVERT(int,value) FROM OPENJSON(@numbers))) ORDER BY StoreNumber", ("@t", actor.TenantId), ("@all", actor.AllStores), ("@numbers", JsonSerializer.Serialize(actor.Stores)));
        var result = new List<object>(); await using var r = await cmd.ExecuteReaderAsync(token); while (await r.ReadAsync(token)) result.Add(new { storeId = r.GetGuid(0), storeNumber = r.GetInt32(1), timeZone = r.GetString(2) }); return result;
    }
}
