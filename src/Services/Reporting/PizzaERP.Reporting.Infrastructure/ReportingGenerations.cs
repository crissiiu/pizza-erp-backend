using System.Data;
using Microsoft.Data.SqlClient;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Reporting.Application;
namespace PizzaERP.Reporting.Infrastructure;

public sealed partial class ReportingStore
{
    public async Task<GenerationView> StartAsync(ReportingActor actor, StartGeneration input, CancellationToken token)
    {
        Demand(actor, true); if (input.CommandId == Guid.Empty) throw new ReportingFault(400, "generation_command_required");
        var hash = Hash(new { input, actor.ActorId });
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token); await Gate(c, tx, actor.TenantId, token);
        await using (var existing = Cmd(c, tx, "SELECT Fingerprint FROM Reporting.Generations WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND Id=@g", ("@t", actor.TenantId), ("@g", input.CommandId)))
        {
            if (await existing.ExecuteScalarAsync(token) is string previous)
            { if (previous != hash) throw new ReportingFault(409, "generation_idempotency_conflict"); await tx.CommitAsync(token); return await GenerationAsync(actor, input.CommandId, token); }
        }
        var active = await Active(c, tx, actor.TenantId, token); if (active != input.ExpectedActive) throw new ReportingFault(412, "active_generation_changed");
        await using (var check = Cmd(c, tx, "SELECT COUNT(*) FROM Reporting.Generations WHERE TenantId=@t AND State IN('Building','Reconciled')", ("@t", actor.TenantId)))
            if (Convert.ToInt32(await check.ExecuteScalarAsync(token)) != 0) throw new ReportingFault(409, "reporting_rebuild_in_progress");
        await using (var create = Cmd(c, tx, "INSERT Reporting.Generations(TenantId,Id,State,PreviousId,ActorId,Fingerprint,Version) VALUES(@t,@g,'Building',@old,@a,@hash,1)", ("@t", actor.TenantId), ("@g", input.CommandId), ("@old", Db(active)), ("@a", actor.ActorId), ("@hash", hash))) await create.ExecuteNonQueryAsync(token);
        foreach (var source in FactNormalizer.Sources)
        { await using var init = Cmd(c, tx, "INSERT Reporting.Sources(TenantId,GenerationId,Source) VALUES(@t,@g,@s)", ("@t", actor.TenantId), ("@g", input.CommandId), ("@s", source)); await init.ExecuteNonQueryAsync(token); }
        await CopyLive(c, tx, actor.TenantId, input.CommandId, token);
        await Audit(c, tx, actor, input.CommandId, input.CommandId, hash, "Start", "Start isolated reporting generation", token);
        await tx.CommitAsync(token); return await GenerationAsync(actor, input.CommandId, token);
    }

    public async Task CaptureRequestAsync(ReportingActor actor, Guid generation, string source, CancellationToken token)
    {
        Demand(actor, true); if (!FactNormalizer.Sources.Contains(source)) throw new ReportingFault(400, "unknown_reporting_source");
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token); await Gate(c, tx, actor.TenantId, token);
        await DemandState(c, tx, actor.TenantId, generation, ["Building"], token);
        await using var cmd = Cmd(c, tx, "UPDATE Reporting.Sources SET RequestedAt=COALESCE(RequestedAt,SYSUTCDATETIME()) WHERE TenantId=@t AND GenerationId=@g AND Source=@s", ("@t", actor.TenantId), ("@g", generation), ("@s", source)); await cmd.ExecuteNonQueryAsync(token); await tx.CommitAsync(token);
    }

    public async Task<GenerationView> ImportAsync(ReportingActor actor, Guid generation, long expectedAfter, ReportingSourcePage page, CancellationToken token)
    {
        Demand(actor, true);
        if (!FactNormalizer.Sources.Contains(page.Source) || page.Next < expectedAfter || page.Next > page.Cutoff || page.Events.Count > 100 || page.CapturedAt > DateTimeOffset.UtcNow.AddMinutes(5) || page.Complete != (page.Next >= page.Cutoff)) throw new ReportingFault(409, "invalid_source_snapshot_page");
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token); await Gate(c, tx, actor.TenantId, token);
        await DemandState(c, tx, actor.TenantId, generation, ["Building"], token);
        var progress = (await Progress(c, tx, actor.TenantId, generation, token)).Single(s => s.Source == page.Source);
        if (progress.Next != expectedAfter) throw new ReportingFault(412, "reporting_source_cursor_changed");
        if (progress.Cutoff is { } cutoff && (cutoff != page.Cutoff || progress.Epoch != page.Epoch)) throw new ReportingFault(409, "source_snapshot_changed");
        if (!page.HistoryVerified || page.Epoch == Guid.Empty)
        {
            await using var error = Cmd(c, tx, "UPDATE Reporting.Sources SET Error='source_history_not_verified' WHERE TenantId=@t AND GenerationId=@g AND Source=@s", ("@t", actor.TenantId), ("@g", generation), ("@s", page.Source)); await error.ExecuteNonQueryAsync(token); await tx.CommitAsync(token); throw new ReportingFault(409, "source_history_not_verified");
        }
        foreach (var m in page.Events)
        {
            if (m.TenantId != actor.TenantId) throw new ReportingFault(409, "source_snapshot_tenant_mismatch");
            foreach (var fact in FactNormalizer.Normalize(page.Source, m))
            {
                await AddFact(c, tx, actor.TenantId, generation, page.Source, fact, token);
                await using var expected = Cmd(c, tx, "IF EXISTS(SELECT 1 FROM Reporting.ExpectedFacts WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND GenerationId=@g AND Source=@s AND FactKey=@key AND Fingerprint<>@hash) THROW 51000,'Conflicting source snapshot effect',1; IF NOT EXISTS(SELECT 1 FROM Reporting.ExpectedFacts WITH(READCOMMITTEDLOCK) WHERE TenantId=@t AND GenerationId=@g AND Source=@s AND FactKey=@key) INSERT Reporting.ExpectedFacts VALUES(@t,@g,@s,@key,@hash)", ("@t", actor.TenantId), ("@g", generation), ("@s", page.Source), ("@key", fact.Key), ("@hash", Hash(fact))); await expected.ExecuteNonQueryAsync(token);
            }
        }
        await using (var advance = Cmd(c, tx, "UPDATE Reporting.Sources SET Epoch=@epoch,Cutoff=@cutoff,NextSequence=@next,Complete=@complete,HistoryVerified=1,CapturedAt=COALESCE(CapturedAt,@at),Error=NULL WHERE TenantId=@t AND GenerationId=@g AND Source=@s", ("@t", actor.TenantId), ("@g", generation), ("@s", page.Source), ("@epoch", page.Epoch), ("@cutoff", page.Cutoff), ("@next", page.Next), ("@complete", page.Complete), ("@at", page.CapturedAt))) await advance.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token); return await GenerationAsync(actor, generation, token);
    }

    public async Task<GenerationView> ReconcileAsync(ReportingActor actor, Guid generation, CancellationToken token)
    {
        Demand(actor, true); await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token); await Gate(c, tx, actor.TenantId, token);
        await DemandState(c, tx, actor.TenantId, generation, ["Building", "Reconciled"], token);
        await Verify(c, tx, actor.TenantId, generation, token);
        await using var update = Cmd(c, tx, "UPDATE Reporting.Generations SET State='Reconciled',Version=Version+1 WHERE TenantId=@t AND Id=@g AND State='Building'", ("@t", actor.TenantId), ("@g", generation)); await update.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token); return await GenerationAsync(actor, generation, token);
    }

    public async Task<GenerationView> ActivateAsync(ReportingActor actor, Guid generation, SwitchGeneration input, CancellationToken token)
    {
        Demand(actor, true); if (input.CommandId == Guid.Empty || string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Trim().Length is < 3 or > 256) throw new ReportingFault(400, "generation_switch_reason_required");
        var hash = Hash(new { generation, input, actor.ActorId });
        await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token); await Gate(c, tx, actor.TenantId, token);
        await using (var prior = Cmd(c, tx, "SELECT Fingerprint FROM Reporting.Audit WHERE TenantId=@t AND CommandId=@id", ("@t", actor.TenantId), ("@id", input.CommandId)))
            if (await prior.ExecuteScalarAsync(token) is string saved)
            { if (saved != hash) throw new ReportingFault(409, "generation_idempotency_conflict"); await tx.CommitAsync(token); return await GenerationAsync(actor, generation, token); }
        var old = await Active(c, tx, actor.TenantId, token); if (old != input.ExpectedActive) throw new ReportingFault(412, "active_generation_changed");
        await DemandState(c, tx, actor.TenantId, generation, ["Reconciled", "Inactive"], token);
        await CopyLive(c, tx, actor.TenantId, generation, token); await Verify(c, tx, actor.TenantId, generation, token);
        if (old is { } previous)
        { await using var deactivate = Cmd(c, tx, "UPDATE Reporting.Generations SET State='Inactive',Version=Version+1 WHERE TenantId=@t AND Id=@g", ("@t", actor.TenantId), ("@g", previous)); await deactivate.ExecuteNonQueryAsync(token); }
        await using (var activate = Cmd(c, tx, "UPDATE Reporting.Generations SET State='Active',Version=Version+1 WHERE TenantId=@t AND Id=@g; IF EXISTS(SELECT 1 FROM Reporting.Active WHERE TenantId=@t) UPDATE Reporting.Active SET GenerationId=@g WHERE TenantId=@t; ELSE INSERT Reporting.Active VALUES(@t,@g)", ("@t", actor.TenantId), ("@g", generation))) await activate.ExecuteNonQueryAsync(token);
        await Audit(c, tx, actor, input.CommandId, generation, hash, "Activate", input.Reason.Trim(), token);
        await tx.CommitAsync(token); return await GenerationAsync(actor, generation, token);
    }

    public async Task AbortAsync(ReportingActor actor, Guid generation, CancellationToken token)
    {
        Demand(actor, true); await using var c = await messages.OpenAsync(token); await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token); await Gate(c, tx, actor.TenantId, token);
        await DemandState(c, tx, actor.TenantId, generation, ["Building", "Reconciled", "Aborted"], token);
        await using var update = Cmd(c, tx, "UPDATE Reporting.Generations SET State='Aborted',Version=Version+1 WHERE TenantId=@t AND Id=@g AND State<>'Aborted'", ("@t", actor.TenantId), ("@g", generation)); await update.ExecuteNonQueryAsync(token); await tx.CommitAsync(token);
    }
    public async Task<GenerationView> GenerationAsync(ReportingActor actor, Guid generation, CancellationToken token)
    {
        Demand(actor, true); await using var c = await messages.OpenAsync(token); string state; Guid? previous; Guid owner; DateTimeOffset at; long version;
        await using (var cmd = Cmd(c, null, "SELECT State,PreviousId,ActorId,CreatedAt,Version FROM Reporting.Generations WHERE TenantId=@t AND Id=@g", ("@t", actor.TenantId), ("@g", generation)))
        { await using var r = await cmd.ExecuteReaderAsync(token); if (!await r.ReadAsync(token)) throw new ReportingFault(404, "generation_not_found"); state = r.GetString(0); previous = r.IsDBNull(1) ? null : r.GetGuid(1); owner = r.GetGuid(2); at = r.GetDateTimeOffset(3); version = r.GetInt64(4); }
        return new(generation, state, previous, owner, at, version, await Progress(c, null, actor.TenantId, generation, token));
    }
    public async Task<IReadOnlyList<GenerationView>> GenerationsAsync(ReportingActor actor, CancellationToken token)
    {
        Demand(actor, true); await using var c = await messages.OpenAsync(token); var ids = new List<Guid>();
        await using (var cmd = Cmd(c, null, "SELECT TOP(20) Id FROM Reporting.Generations WHERE TenantId=@t ORDER BY CreatedAt DESC,Id", ("@t", actor.TenantId)))
        { await using var r = await cmd.ExecuteReaderAsync(token); while (await r.ReadAsync(token)) ids.Add(r.GetGuid(0)); }
        var result = new List<GenerationView>(); foreach (var id in ids) result.Add(await GenerationAsync(actor, id, token)); return result;
    }
    private static async Task<IReadOnlyList<SourceProgress>> Progress(SqlConnection c, SqlTransaction? tx, Guid tenant, Guid generation, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, """
            SELECT s.Source,s.Epoch,s.Cutoff,s.NextSequence,s.Complete,s.HistoryVerified,s.CapturedAt,
              (SELECT COUNT(*) FROM Reporting.ExpectedFacts e WHERE e.TenantId=s.TenantId AND e.GenerationId=s.GenerationId AND e.Source=s.Source),
              (SELECT COUNT(*) FROM Reporting.ExpectedFacts e LEFT JOIN Reporting.Facts f ON f.TenantId=e.TenantId AND f.GenerationId=e.GenerationId AND f.Source=e.Source AND f.FactKey=e.FactKey WHERE e.TenantId=s.TenantId AND e.GenerationId=s.GenerationId AND e.Source=s.Source AND (f.FactKey IS NULL OR f.Fingerprint<>e.Fingerprint))
                + (SELECT COUNT(*) FROM Reporting.LiveJournal j WHERE j.TenantId=s.TenantId AND j.Source=s.Source AND j.ReceivedAt<=s.RequestedAt AND NOT EXISTS(SELECT 1 FROM Reporting.ExpectedFacts e WHERE e.TenantId=s.TenantId AND e.GenerationId=s.GenerationId AND e.Source=j.Source AND e.FactKey=j.FactKey))
                + CASE WHEN s.Complete=1 AND s.RequestedAt IS NULL THEN 1 ELSE 0 END,s.Error
            FROM Reporting.Sources s WHERE s.TenantId=@t AND s.GenerationId=@g ORDER BY s.Source
            """, ("@t", tenant), ("@g", generation));
        var result = new List<SourceProgress>(); await using var r = await cmd.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token)) result.Add(new(r.GetString(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.IsDBNull(2) ? null : r.GetInt64(2), r.GetInt64(3), r.GetBoolean(4), r.GetBoolean(5), r.IsDBNull(6) ? null : r.GetDateTimeOffset(6), r.GetInt32(7), r.GetInt32(8), r.IsDBNull(9) ? null : r.GetString(9))); return result;
    }
    private static async Task Verify(SqlConnection c, SqlTransaction tx, Guid tenant, Guid generation, CancellationToken token)
    {
        var sources = await Progress(c, tx, tenant, generation, token);
        if (sources.Count != FactNormalizer.Sources.Length || sources.Any(s => !s.Complete || !s.HistoryVerified || s.Epoch is null || s.Error is not null || s.Mismatches != 0)) throw new ReportingFault(409, "source_reconciliation_incomplete");
        await using var money = Cmd(c, tx, """
            SELECT COUNT(*) FROM (
              SELECT f.ReferenceId,f.Unit FROM Reporting.Facts f
              JOIN Reporting.ExpectedFacts e ON e.TenantId=f.TenantId AND e.GenerationId=f.GenerationId AND e.Source=f.Source AND e.FactKey=f.FactKey
              WHERE f.TenantId=@t AND f.GenerationId=@g AND f.Source='payment'
              GROUP BY f.ReferenceId,f.Unit
              HAVING SUM(CASE WHEN Metric='refunded' THEN Value ELSE 0 END)>SUM(CASE WHEN Metric IN('cash_collected','online_captured') THEN Value ELSE 0 END)
            ) mismatches
            """, ("@t", tenant), ("@g", generation));
        if (Convert.ToInt32(await money.ExecuteScalarAsync(token)) != 0) throw new ReportingFault(409, "reporting_money_history_incomplete");
        await using var scope = Cmd(c, tx, "SELECT COUNT(*) FROM Reporting.Facts f WHERE f.TenantId=@t AND f.GenerationId=@g AND f.Source='payment' AND f.StoreId IS NULL AND NOT EXISTS(SELECT 1 FROM Reporting.OrderStores o WHERE o.TenantId=@t AND o.GenerationId=@g AND o.OrderId=f.ReferenceId)", ("@t", tenant), ("@g", generation));
        if (Convert.ToInt32(await scope.ExecuteScalarAsync(token)) != 0) throw new ReportingFault(409, "reporting_order_scope_incomplete");
        await using var mappings = Cmd(c, tx, "SELECT COUNT(*) FROM Reporting.Facts f WHERE f.TenantId=@t AND f.GenerationId=@g AND f.StoreId IS NOT NULL AND NOT EXISTS(SELECT 1 FROM Reporting.StoreScopes s WHERE s.TenantId=@t AND s.StoreId=f.StoreId)", ("@t", tenant), ("@g", generation));
        if (Convert.ToInt32(await mappings.ExecuteScalarAsync(token)) != 0) throw new ReportingFault(409, "reporting_store_snapshot_required");
        await using var cod = Cmd(c, tx, """
            SELECT COUNT(*) FROM Reporting.Facts due JOIN Reporting.Facts cash
              ON cash.TenantId=due.TenantId AND cash.GenerationId=due.GenerationId AND cash.ReferenceId=due.ReferenceId AND cash.Metric='cash_collected'
              WHERE due.TenantId=@t AND due.GenerationId=@g AND due.Metric='cod_due'
                AND (cash.Unit<>due.Unit OR cash.Value<>due.Value OR cash.StoreId<>due.StoreId)
            """, ("@t", tenant), ("@g", generation));
        if (Convert.ToInt32(await cod.ExecuteScalarAsync(token)) != 0) throw new ReportingFault(409, "reporting_cod_source_mismatch");
    }
    private static async Task DemandState(SqlConnection c, SqlTransaction tx, Guid tenant, Guid generation, string[] states, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, "SELECT State FROM Reporting.Generations WHERE TenantId=@t AND Id=@g", ("@t", tenant), ("@g", generation));
        if (await cmd.ExecuteScalarAsync(token) is not string state) throw new ReportingFault(404, "generation_not_found");
        if (!states.Contains(state)) throw new ReportingFault(409, "generation_state_conflict");
    }
    private static async Task CopyLive(SqlConnection c, SqlTransaction tx, Guid tenant, Guid generation, CancellationToken token)
    {
        await using var cmd = Cmd(c, tx, """
            IF EXISTS(SELECT 1 FROM Reporting.LiveJournal j JOIN Reporting.Facts f ON f.TenantId=j.TenantId AND f.Source=j.Source AND f.FactKey=j.FactKey AND f.GenerationId=@g WHERE j.TenantId=@t AND f.Fingerprint<>j.Fingerprint) THROW 51000,'Conflicting reporting catchup effect',1;
            INSERT Reporting.Facts SELECT j.TenantId,@g,j.Source,j.FactKey,j.Fingerprint,
              JSON_VALUE(j.Document,'$.metric'),JSON_VALUE(j.Document,'$.unit'),CONVERT(decimal(28,4),JSON_VALUE(j.Document,'$.value')),
              CONVERT(uniqueidentifier,JSON_VALUE(j.Document,'$.storeId')),CONVERT(uniqueidentifier,JSON_VALUE(j.Document,'$.referenceId')),
              JSON_VALUE(j.Document,'$.dimension'),CONVERT(datetimeoffset,JSON_VALUE(j.Document,'$.occurredAt')),j.Document
              FROM Reporting.LiveJournal j WHERE j.TenantId=@t AND NOT EXISTS(SELECT 1 FROM Reporting.Facts f WHERE f.TenantId=@t AND f.GenerationId=@g AND f.Source=j.Source AND f.FactKey=j.FactKey);
            IF EXISTS(SELECT ReferenceId FROM Reporting.Facts WHERE TenantId=@t AND GenerationId=@g AND Source='ordering' GROUP BY ReferenceId HAVING COUNT(DISTINCT StoreId)>1) THROW 51000,'Conflicting catchup order scope',1;
            INSERT Reporting.OrderStores SELECT DISTINCT f.TenantId,@g,f.ReferenceId,f.StoreId FROM Reporting.Facts f WHERE f.TenantId=@t AND f.GenerationId=@g AND f.Source='ordering' AND f.StoreId IS NOT NULL AND NOT EXISTS(SELECT 1 FROM Reporting.OrderStores s WHERE s.TenantId=@t AND s.GenerationId=@g AND s.OrderId=f.ReferenceId);
            """, ("@t", tenant), ("@g", generation)); await cmd.ExecuteNonQueryAsync(token);
    }
    private static async Task Audit(SqlConnection c, SqlTransaction tx, ReportingActor actor, Guid command, Guid generation, string hash, string action, string reason, CancellationToken token)
    { await using var cmd = Cmd(c, tx, "INSERT Reporting.Audit(TenantId,CommandId,Fingerprint,GenerationId,ActorId,Action,Reason) VALUES(@t,@id,@hash,@g,@a,@action,@reason)", ("@t", actor.TenantId), ("@id", command), ("@hash", hash), ("@g", generation), ("@a", actor.ActorId), ("@action", action), ("@reason", reason)); await cmd.ExecuteNonQueryAsync(token); }
}
