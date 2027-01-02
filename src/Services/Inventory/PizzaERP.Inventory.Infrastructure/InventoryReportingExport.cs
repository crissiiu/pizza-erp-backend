using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using PizzaERP.Messaging.Kafka;
namespace PizzaERP.Inventory.Infrastructure;

public static class InventoryReportingExport
{
    // Older committed events omitted item quantities. The owner alone can reconstruct that additive field
    // from its append-only committed stock ledger; Reporting never opens Inventory's database.
    public static async Task<ReportingSourcePage> EnrichAsync(string connection, ReportingSourcePage page, CancellationToken token)
    {
        var missing = page.Events.Where(m => m.Type == "InventoryCommitted" && !m.Payload.TryGetProperty("items", out _)).ToArray();
        if (missing.Length == 0) return page;
        var tenant = missing[0].TenantId; var snapshots = new Dictionary<Guid, List<(Guid Store, Guid Ingredient, decimal Quantity)>>();
        await using var c = new SqlConnection(connection); await c.OpenAsync(token);
        await using var cmd = new SqlCommand("SELECT ReferenceId,StoreId,IngredientId,-OnHandDelta FROM Inventory.Ledger WHERE TenantId=@t AND Kind='Committed' AND ReferenceId IN(SELECT CONVERT(uniqueidentifier,value) FROM OPENJSON(@orders))", c);
        cmd.Parameters.AddWithValue("@t", tenant); cmd.Parameters.AddWithValue("@orders", JsonSerializer.Serialize(missing.Select(m => m.AggregateId)));
        await using (var r = await cmd.ExecuteReaderAsync(token)) while (await r.ReadAsync(token))
        { var id = r.GetGuid(0); if (!snapshots.TryGetValue(id, out var rows)) snapshots[id] = rows = []; rows.Add((r.GetGuid(1), r.GetGuid(2), r.GetDecimal(3))); }
        var result = new List<IntegrationMessage>();
        foreach (var m in page.Events)
        {
            if (m.Type != "InventoryCommitted" || m.Payload.TryGetProperty("items", out _)) { result.Add(m); continue; }
            if (m.TenantId != tenant || !snapshots.TryGetValue(m.AggregateId, out var value) || value.Count is < 1 or > 1000 || value.Any(v => v.Store != m.Payload.GetProperty("storeId").GetGuid() || v.Quantity <= 0)) throw new InvalidDataException("Inventory export history requires owner reconciliation");
            var items = value.GroupBy(v => v.Ingredient).Select(g => new { ingredientId = g.Key, quantity = g.Sum(v => v.Quantity) }).OrderBy(v => v.ingredientId).ToArray();
            var payload = JsonSerializer.SerializeToNode(m.Payload, IntegrationMessage.Json)!.AsObject(); payload["items"] = JsonSerializer.SerializeToNode(items, IntegrationMessage.Json);
            result.Add(m with { Payload = JsonSerializer.SerializeToElement(payload, IntegrationMessage.Json) });
        }
        return page with { Events = result };
    }
}
