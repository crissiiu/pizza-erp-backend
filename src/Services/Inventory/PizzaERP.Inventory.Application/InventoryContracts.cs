using System.Security.Claims;
namespace PizzaERP.Inventory.Application;

public sealed class InventoryFault(int status, string code) : Exception(code)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}
public sealed record RecipeLine(int VariantId, Guid RecipeVersion, int Quantity);
public sealed record ReserveInput(Guid StoreId, Guid OrderId, DateTimeOffset ExpiresAt, IReadOnlyList<RecipeLine> Lines);
public sealed record ReceiptInput(Guid ReceiptId, int IngredientId, decimal Quantity, string Unit);
public sealed record StockBalance(Guid IngredientId, decimal OnHand, decimal Reserved) { public decimal Available => OnHand - Reserved; }
public sealed record ReservationView(Guid StoreId, Guid OrderId, DateTimeOffset ExpiresAt, string Status, string? Reason, string Items);
public sealed record LedgerEntry(long Id, Guid IngredientId, Guid ReferenceId, string Kind, decimal OnHandDelta, decimal ReservedDelta, DateTimeOffset CreatedAt);
public sealed record InventoryCommand(Guid CommandId, Guid StoreId, Guid OrderId, DateTimeOffset? ExpiresAt, IReadOnlyList<RecipeLine>? Lines);
public sealed record InventoryActor(Guid TenantId, bool AllStores, IReadOnlySet<int> Stores)
{
    public void Demand(Guid store)
    {
        if (TenantId == Guid.Empty || store == Guid.Empty) throw new InventoryFault(400, "invalid_store");
        if (!AllStores && Stores.Count == 0) throw new InventoryFault(403, "store_forbidden");
    }
    public static InventoryActor From(ClaimsPrincipal user)
    {
        if (!Guid.TryParse(user.FindFirst("tenant")?.Value, out var tenant) || tenant == Guid.Empty) throw new InventoryFault(403, "tenant_required");
        var stores = user.FindAll("store").Select(c => int.TryParse(c.Value, out var id) ? id : 0).Where(x => x > 0).ToHashSet();
        return new(tenant, user.HasClaim("all_stores", "true"), stores);
    }
}
// Deterministic wire mapping scoped by TenantId; never create a new random ID on redelivery.
public static class IngredientIdentity
{
    public static Guid FromCatalog(int id) => id > 0 ? Guid.Parse($"10000000-0000-0000-0000-{id:x12}") : throw new ArgumentException("Positive Catalog ingredient ID required.");
}
public static class IngredientUnits
{
    public const decimal Maximum = 99999999999999.9999m;
    public static (string Unit, decimal Quantity) Normalize(string unit, decimal quantity)
    {
        if (quantity <= 0) throw new ArgumentException("Positive quantity required.");
        var result = unit?.Trim().ToLowerInvariant() switch
        {
            "g" => ("g", quantity), "kg" => ("g", checked(quantity * 1000)),
            "ml" => ("ml", quantity), "l" => ("ml", checked(quantity * 1000)),
            "ea" or "piece" => ("ea", quantity),
            _ => throw new ArgumentException("Unsupported unit; use g/kg/ml/l/ea/piece.")
        };
        if (result.Item2 > Maximum || decimal.Round(result.Item2, 4) != result.Item2 || (result.Item1 == "ea" && decimal.Truncate(result.Item2) != result.Item2))
            throw new ArgumentException("Quantity exceeds precision or range.");
        return result;
    }
}

