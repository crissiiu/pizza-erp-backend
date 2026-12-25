namespace PizzaERP.Inventory.Application;
public sealed record IngredientQuantity(Guid IngredientId,decimal Quantity);
public sealed record ReservationRequest(Guid TenantId,Guid StoreId,Guid OrderId,DateTimeOffset ExpiresAt,IReadOnlyList<IngredientQuantity> Items);
public interface IStockReservationRepository
{
 Task ReceiveAsync(Guid tenantId,Guid storeId,Guid ingredientId,Guid receiptId,decimal quantity,CancellationToken token);
 Task<bool> ReserveAsync(ReservationRequest request,CancellationToken token);
 Task<bool> CommitAsync(Guid tenantId,Guid orderId,DateTimeOffset now,CancellationToken token);
 Task<bool> ReleaseAsync(Guid tenantId,Guid orderId,CancellationToken token);
}
