namespace PizzaERP.Kitchen.Domain;
public enum TicketState { Accepted,Preparing,Ready,HandedOver,Cancelled,Rejected,Expired }
public sealed class KitchenTicket
{
    public Guid OrderId { get; }
    public TicketState State { get; private set; }=TicketState.Accepted;
    public KitchenTicket(Guid orderId){if(orderId==Guid.Empty)throw new ArgumentException("Order required.");OrderId=orderId;}
    public static KitchenTicket Restore(Guid orderId,TicketState state)
    {if(!Enum.IsDefined(state))throw new ArgumentException("Invalid ticket state.");return new(orderId){State=state};}
    public void Start(bool confirmed){if(!confirmed)throw new InvalidOperationException("Order must be confirmed before cooking.");if(State==TicketState.Preparing)return;if(State!=TicketState.Accepted)throw new InvalidOperationException("Invalid transition.");State=TicketState.Preparing;}
    public void Ready(){if(State==TicketState.Ready)return;if(State!=TicketState.Preparing)throw new InvalidOperationException("Not preparing.");State=TicketState.Ready;}
    public void HandOver(){if(State==TicketState.HandedOver)return;if(State!=TicketState.Ready)throw new InvalidOperationException("Not ready.");State=TicketState.HandedOver;}
    public void Cancel(){if(State==TicketState.Cancelled)return;if(State!=TicketState.Accepted)throw new InvalidOperationException("Use explicit waste/refund workflow after cooking starts.");State=TicketState.Cancelled;}
}
