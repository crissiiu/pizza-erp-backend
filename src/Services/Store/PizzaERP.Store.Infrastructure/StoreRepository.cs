using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using PizzaERP.Messaging.Kafka;
using PizzaERP.Store.Application;
using PizzaERP.Store.Domain;

namespace PizzaERP.Store.Infrastructure;

public sealed class StoreRepository(string connectionString, TimeProvider clock) : IStoreRepository
{
    public const string Topic = "pizza.store.events.v1";

    // Offline backfill only. Caller must stop the legacy writer and supply the audited GUID/legacy-number mapping.
    // An existing tenant is never overwritten; all rows and initial publications commit atomically.
    public async Task ImportAsync(StoreActor actor, StoreSnapshot[] stores, CancellationToken token = default)
    {
        if (!actor.AllStores || stores.Length == 0) throw new ArgumentException("Explicit nonempty import required.");
        foreach (var store in stores)
        {
            store.Validate();
            if (store.TenantId != actor.TenantId || store.Version != 1 || store.IsOpen)
                throw new ArgumentException("Import requires tenant-matched v1 closed stores; open explicitly after reconciliation.");
        }
        await using var c = new SqlConnection(connectionString); await c.OpenAsync(token);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        await using var check = new SqlCommand("SELECT COUNT(*) FROM Store.Branches WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@tenant", c, tx);
        check.Parameters.AddWithValue("@tenant", actor.TenantId);
        if (Convert.ToInt32(await check.ExecuteScalarAsync(token)) != 0) throw new InvalidOperationException("Import target tenant must be empty.");
        await using var toggle = new SqlCommand("SET IDENTITY_INSERT Store.Branches ON", c, tx); await toggle.ExecuteNonQueryAsync(token);
        foreach (var store in stores)
        {
            var now = clock.GetUtcNow();
            await using var insert = new SqlCommand("INSERT Store.Branches(TenantId,Id,StoreNumber,Code,Version,Snapshot,VerifiedAt) VALUES(@tenant,@id,@number,@code,1,@body,@now)", c, tx);
            insert.Parameters.AddWithValue("@tenant", store.TenantId); insert.Parameters.AddWithValue("@id", store.Id);
            insert.Parameters.AddWithValue("@number", store.StoreNumber); insert.Parameters.AddWithValue("@code", store.Definition.Code.Trim());
            insert.Parameters.AddWithValue("@body", Json(store)); insert.Parameters.AddWithValue("@now", now);
            await insert.ExecuteNonQueryAsync(token);
            await SaveAsync(c, tx, store, "StoreUpdated.v1", now, token);
        }
        toggle.CommandText = "SET IDENTITY_INSERT Store.Branches OFF"; await toggle.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
    }

    private static StoreSnapshot Read(string json) => JsonSerializer.Deserialize<StoreSnapshot>(json, IntegrationMessage.Json)!;
    private static string Json(StoreSnapshot store) => JsonSerializer.Serialize(store, IntegrationMessage.Json);

    public async Task<StoreSnapshot[]> ListAsync(StoreActor actor, CancellationToken token)
    {
        await using var c = new SqlConnection(connectionString); await c.OpenAsync(token);
        await using var cmd = new SqlCommand("SELECT Snapshot FROM Store.Branches WHERE TenantId=@tenant ORDER BY StoreNumber", c);
        cmd.Parameters.AddWithValue("@tenant", actor.TenantId);
        var stores = new List<StoreSnapshot>();
        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var store = Read(reader.GetString(0));
            if (actor.CanAccess(store.StoreNumber)) stores.Add(store);
        }
        return stores.ToArray();
    }

    public async Task<StoreSnapshot> GetAsync(StoreActor actor, Guid id, CancellationToken token)
    {
        await using var c = new SqlConnection(connectionString); await c.OpenAsync(token);
        var store = await LoadAsync(c, null, actor.TenantId, id, false, token);
        actor.Require(store); return store;
    }

    private static async Task<StoreSnapshot> LoadAsync(SqlConnection c, SqlTransaction? tx, Guid tenant, Guid id, bool locked, CancellationToken token)
    {
        await using var cmd = new SqlCommand("SELECT Snapshot FROM Store.Branches " + (locked ? "WITH(UPDLOCK,HOLDLOCK) " : "") + "WHERE TenantId=@tenant AND Id=@id", c, tx);
        cmd.Parameters.AddWithValue("@tenant", tenant); cmd.Parameters.AddWithValue("@id", id);
        return await cmd.ExecuteScalarAsync(token) is string body ? Read(body) : throw new StoreFault(404, "store_not_found");
    }

    public async Task<StoreSnapshot> CreateAsync(StoreActor actor, StoreDefinition definition, CancellationToken token)
    {
        if (!actor.AllStores) throw new StoreFault(403, "all_stores_required");
        definition.Validate();
        await using var c = new SqlConnection(connectionString); await c.OpenAsync(token);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var store = new StoreSnapshot(Guid.NewGuid(), actor.TenantId, 1, 1, false, definition);
        var now = clock.GetUtcNow();
        await using var insert = new SqlCommand("INSERT Store.Branches(TenantId,Id,Code,Version,Snapshot,VerifiedAt) OUTPUT inserted.StoreNumber VALUES(@tenant,@id,@code,1,@body,@now)", c, tx);
        insert.Parameters.AddWithValue("@tenant", actor.TenantId); insert.Parameters.AddWithValue("@id", store.Id);
        insert.Parameters.AddWithValue("@code", definition.Code.Trim()); insert.Parameters.AddWithValue("@body", Json(store)); insert.Parameters.AddWithValue("@now", now);
        try
        {
            store = store with { StoreNumber = Convert.ToInt32(await insert.ExecuteScalarAsync(token)) };
            await SaveAsync(c, tx, store, "StoreUpdated.v1", now, token);
            await tx.CommitAsync(token); return store;
        }
        catch (SqlException e) when (e.Number is 2601 or 2627) { throw new StoreFault(409, "store_code_exists"); }
    }

    public async Task<StoreSnapshot> ChangeAsync(StoreActor actor, Guid id, long expectedVersion, StoreDefinition? definition, bool? isOpen, CancellationToken token)
    {
        definition?.Validate();
        await using var c = new SqlConnection(connectionString); await c.OpenAsync(token);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var current = await LoadAsync(c, tx, actor.TenantId, id, true, token); actor.Require(current);
        if (current.Version != expectedVersion) throw new StoreFault(412, "store_version_conflict");
        if (definition is null && isOpen == current.IsOpen) { await tx.CommitAsync(token); return current; }
        var changed = current with { Version = checked(current.Version + 1), Definition = definition ?? current.Definition, IsOpen = isOpen ?? current.IsOpen };
        var type = isOpen.HasValue && changed.IsOpen != current.IsOpen ? (changed.IsOpen ? "StoreOpened.v1" : "StoreClosed.v1") : "StoreUpdated.v1";
        try { await SaveAsync(c, tx, changed, type, clock.GetUtcNow(), token); await tx.CommitAsync(token); return changed; }
        catch (SqlException e) when (e.Number is 2601 or 2627) { throw new StoreFault(409, "store_code_exists"); }
    }

    private static async Task SaveAsync(SqlConnection c, SqlTransaction tx, StoreSnapshot store, string type, DateTimeOffset now, CancellationToken token)
    {
        await using var cmd = new SqlCommand("UPDATE Store.Branches SET Code=@code,Version=@version,Snapshot=@body,VerifiedAt=@now WHERE TenantId=@tenant AND Id=@id", c, tx);
        cmd.Parameters.AddWithValue("@tenant", store.TenantId); cmd.Parameters.AddWithValue("@id", store.Id);
        cmd.Parameters.AddWithValue("@code", store.Definition.Code.Trim()); cmd.Parameters.AddWithValue("@version", store.Version);
        cmd.Parameters.AddWithValue("@body", Json(store)); cmd.Parameters.AddWithValue("@now", now);
        await cmd.ExecuteNonQueryAsync(token);
        var message = IntegrationMessage.Create(type, store.TenantId, store.Id, store.Version, new { store, verifiedAt = now }) with { OccurredAtUtc = now };
        await MessageStore.EnqueueAsync(c, tx, Topic, message, token);
    }

    // Source verification, not consumer arrival, is the freshness clock. Every snapshot is read under the same lock used by changes.
    public async Task<int> VerifyDueAsync(CancellationToken token)
    {
        await using var c = new SqlConnection(connectionString); await c.OpenAsync(token);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var now = clock.GetUtcNow();
        await using var cmd = new SqlCommand("SELECT TOP(100) Snapshot FROM Store.Branches WITH(UPDLOCK,HOLDLOCK) WHERE VerifiedAt<=@due ORDER BY VerifiedAt", c, tx);
        cmd.Parameters.AddWithValue("@due", now.AddSeconds(-20));
        var stores = new List<StoreSnapshot>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) stores.Add(Read(reader.GetString(0)));
        foreach (var store in stores) await SaveAsync(c, tx, store, "StoreUpdated.v1", now, token);
        await tx.CommitAsync(token); return stores.Count;
    }
}
