namespace PizzaERP.Inventory.Domain;
public sealed class StockItem
{
    public Guid IngredientId { get; }
    public decimal OnHand { get; private set; }
    public decimal Reserved { get; private set; }
    public decimal Available => OnHand-Reserved;
    public StockItem(Guid ingredientId,decimal onHand) { if(ingredientId==Guid.Empty || onHand<0)throw new ArgumentException("Invalid stock.");IngredientId=ingredientId;OnHand=onHand; }
    public void Receive(decimal quantity){Positive(quantity);OnHand+=quantity;}
    public void Reserve(decimal quantity){Positive(quantity);if(Available<quantity)throw new InvalidOperationException("Insufficient stock.");Reserved+=quantity;}
    public void Release(decimal quantity){Positive(quantity);if(Reserved<quantity)throw new InvalidOperationException("Invalid release.");Reserved-=quantity;}
    public void Commit(decimal quantity){Positive(quantity);if(Reserved<quantity)throw new InvalidOperationException("Reservation missing.");Reserved-=quantity;OnHand-=quantity;}
    private static void Positive(decimal quantity){if(quantity<=0)throw new ArgumentOutOfRangeException(nameof(quantity));}
}
public enum ReservationState { Held,Committed,Released,Expired }
public sealed class Reservation
{
    public Guid OrderId { get; }
    public DateTimeOffset ExpiresAt { get; }
    public ReservationState State { get; private set; }=ReservationState.Held;
    public Reservation(Guid orderId,DateTimeOffset expiresAt){if(orderId==Guid.Empty)throw new ArgumentException("Order required.");OrderId=orderId;ExpiresAt=expiresAt;}
    public bool Commit(DateTimeOffset now)
    {
        if(State==ReservationState.Committed)return false;
        if(State!=ReservationState.Held || now>=ExpiresAt)throw new InvalidOperationException("Reservation is no longer valid.");State=ReservationState.Committed;return true;
    }
    public bool Release(){if(State is ReservationState.Released or ReservationState.Expired)return false;if(State==ReservationState.Committed)throw new InvalidOperationException("Cannot return consumed stock as reservation release.");State=ReservationState.Released;return true;}
    public bool Expire(DateTimeOffset now){if(now<ExpiresAt || State!=ReservationState.Held)return false;State=ReservationState.Expired;return true;}
}
