namespace PizzaERP.Notification.Domain;
public enum DeliveryState { Pending,Delivered,RetryPending,DeadLetter }
public sealed class Delivery
{
    public Guid Id { get; }
    public int Attempts { get; private set; }
    public DeliveryState State { get; private set; }=DeliveryState.Pending;
    public Delivery(Guid id){if(id==Guid.Empty)throw new ArgumentException("Delivery required.");Id=id;}
    public bool BeginAttempt(){if(State is DeliveryState.Delivered or DeliveryState.DeadLetter)return false;Attempts++;return true;}
    public void Delivered(){if(Attempts==0)throw new InvalidOperationException("No attempt.");State=DeliveryState.Delivered;}
    public void Failed(int maxAttempts){if(maxAttempts<1)throw new ArgumentException("Positive retry limit required.");if(State==DeliveryState.Delivered)throw new InvalidOperationException("Already delivered.");State=Attempts>=maxAttempts?DeliveryState.DeadLetter:DeliveryState.RetryPending;}
}
