using System.Security.Claims;
using PizzaERP.Store.Domain;

namespace PizzaERP.Store.Application;

public sealed class StoreFault(int status, string code) : Exception(code)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

public sealed record StoreActor(Guid TenantId, bool AllStores, int[] StoreNumbers)
{
    public static StoreActor From(ClaimsPrincipal principal)
    {
        if (!Guid.TryParse(principal.FindFirst("tenant")?.Value, out var tenant) || tenant == Guid.Empty)
            throw new StoreFault(403, "tenant_required");
        return new(tenant, principal.HasClaim("all_stores", "true"), principal.FindAll("store")
            .Select(c => int.TryParse(c.Value, out var n) ? n : 0).Where(n => n > 0).Distinct().ToArray());
    }

    public bool CanAccess(int number) => AllStores || StoreNumbers.Contains(number);
    public void Require(StoreSnapshot store)
    {
        if (store.TenantId != TenantId || !CanAccess(store.StoreNumber)) throw new StoreFault(404, "store_not_found");
    }
}

public interface IStoreRepository
{
    Task<StoreSnapshot[]> ListAsync(StoreActor actor, CancellationToken token);
    Task<StoreSnapshot> GetAsync(StoreActor actor, Guid id, CancellationToken token);
    Task<StoreSnapshot> CreateAsync(StoreActor actor, StoreDefinition definition, CancellationToken token);
    Task<StoreSnapshot> ChangeAsync(StoreActor actor, Guid id, long expectedVersion, StoreDefinition? definition, bool? isOpen, CancellationToken token);
}
