namespace PizzaERP.Ordering.Domain;
public enum PaymentFlow { Immediate, AuthorizeCapture }
public enum CheckoutState { PendingInventory, AwaitingPayment, AwaitingKitchen, CapturingPayment, CommittingInventory, Confirmed, Preparing, Ready, Completed, Cancelling, RefundPending, Cancelled, ManualReview }
public enum CheckoutFact { InventoryReserved, InventoryRejected, PaymentAuthorized, PaymentFailed, PaymentUnknown, KitchenAccepted, KitchenRejected, PaymentCaptured, InventoryCommitted, KitchenStarted, KitchenReady, HandedOver, RefundCompleted, ResourcesReleased }
public sealed record OrderLine(Guid ProductId, string Name, int Quantity, decimal UnitPrice, string Currency, long RecipeVersion)
{
    public decimal Total => Quantity * UnitPrice;
    public void Validate()
    {
        if(ProductId==Guid.Empty || string.IsNullOrWhiteSpace(Name) || Quantity<1 || UnitPrice<0 || Currency.Length!=3 || RecipeVersion<1) throw new ArgumentException("Invalid order line.");
    }
}
public sealed class Order
{
    public Guid Id { get; }
    public Guid TenantId { get; }
    public Guid StoreId { get; }
    public Guid CustomerId { get; }
    public IReadOnlyList<OrderLine> Lines { get; }
    public decimal Total { get; }
    public string Currency { get; }
    public Order(Guid id,Guid tenantId,Guid storeId,Guid customerId,IEnumerable<OrderLine> lines)
    {
        if(new[]{id,tenantId,storeId,customerId}.Any(x=>x==Guid.Empty))throw new ArgumentException("IDs required.");
        var snapshot=lines.ToArray();if(snapshot.Length==0 || snapshot.Length>100)throw new ArgumentException("Order must contain 1–100 lines.");
        foreach(var line in snapshot)line.Validate();
        if(snapshot.Select(x=>x.Currency).Distinct().Count()!=1)throw new ArgumentException("Mixed currencies.");
        Id=id;TenantId=tenantId;StoreId=storeId;CustomerId=customerId;Lines=Array.AsReadOnly(snapshot);Currency=snapshot[0].Currency;Total=snapshot.Sum(x=>x.Total);
    }
}
public sealed class CheckoutSaga
{
    public CheckoutState State { get; private set; } = CheckoutState.PendingInventory;
    public DateTimeOffset Deadline { get; }
    public bool Captured { get; private set; }
    public long Version { get; private set; }=1;
    private readonly PaymentFlow flow;
    public CheckoutSaga(DateTimeOffset deadline, PaymentFlow flow=PaymentFlow.Immediate) { this.flow=flow; if(deadline<=DateTimeOffset.UtcNow)throw new ArgumentException("Future deadline required.");Deadline=deadline; }
    // Null means duplicate/irrelevant fact. The infrastructure inbox handles message identity separately.
    public string? Apply(CheckoutFact fact,DateTimeOffset now)
    {
        if(fact==CheckoutFact.PaymentCaptured && State is CheckoutState.Cancelling or CheckoutState.Cancelled or CheckoutState.RefundPending or CheckoutState.ManualReview)
        { Captured=true;State=CheckoutState.RefundPending;Version++;return "RefundPayment"; }
        if(fact==CheckoutFact.PaymentAuthorized && State is CheckoutState.Cancelling or CheckoutState.Cancelled) { State=CheckoutState.Cancelling;Version++;return "VoidPaymentAndReleaseResources"; }
        if(now>=Deadline && State is not (CheckoutState.Confirmed or CheckoutState.Preparing or CheckoutState.Ready or CheckoutState.Completed or CheckoutState.RefundPending or CheckoutState.Cancelled or CheckoutState.ManualReview))return Expire(now);
        var transition=(State,fact) switch
        {
            (CheckoutState.PendingInventory,CheckoutFact.InventoryReserved) when flow==PaymentFlow.Immediate=>(CheckoutState.AwaitingKitchen,"RequestKitchenAcceptance"),
            (CheckoutState.AwaitingKitchen,CheckoutFact.KitchenAccepted) when flow==PaymentFlow.Immediate=>(CheckoutState.AwaitingPayment,"RequestPayment"),
            (CheckoutState.AwaitingKitchen,CheckoutFact.KitchenRejected) when flow==PaymentFlow.Immediate=>(CheckoutState.Cancelling,"ReleaseResources"),
            (CheckoutState.AwaitingPayment,CheckoutFact.PaymentCaptured) when flow==PaymentFlow.Immediate=>(CheckoutState.CommittingInventory,"CommitInventory"),
            (CheckoutState.PendingInventory,CheckoutFact.InventoryReserved)=>(CheckoutState.AwaitingPayment,"AuthorizePayment"),
            (CheckoutState.PendingInventory,CheckoutFact.InventoryRejected)=>(CheckoutState.Cancelling,"ReleaseResources"),
            (CheckoutState.AwaitingPayment,CheckoutFact.PaymentAuthorized)=>(CheckoutState.AwaitingKitchen,"RequestKitchenAcceptance"),
            (CheckoutState.AwaitingPayment,CheckoutFact.PaymentFailed)=>(CheckoutState.Cancelling,"ReleaseResources"),
            (CheckoutState.AwaitingPayment,CheckoutFact.PaymentUnknown)=>(CheckoutState.AwaitingPayment,"ReconcilePayment"),
            (CheckoutState.AwaitingKitchen,CheckoutFact.KitchenAccepted)=>(CheckoutState.CapturingPayment,"CapturePayment"),
            (CheckoutState.AwaitingKitchen,CheckoutFact.KitchenRejected)=>(CheckoutState.Cancelling,"VoidPaymentAndReleaseResources"),
            (CheckoutState.CapturingPayment,CheckoutFact.PaymentCaptured)=>(CheckoutState.CommittingInventory,"CommitInventory"),
            (CheckoutState.CommittingInventory,CheckoutFact.InventoryCommitted)=>(CheckoutState.Confirmed,"StartKitchenPreparation"),
            (CheckoutState.Confirmed,CheckoutFact.KitchenStarted)=>(CheckoutState.Preparing,"OrderPreparing"),
            (CheckoutState.Preparing,CheckoutFact.KitchenReady)=>(CheckoutState.Ready,"OrderReady"),
            (CheckoutState.Ready,CheckoutFact.HandedOver)=>(CheckoutState.Completed,"OrderCompleted"),
            (CheckoutState.RefundPending,CheckoutFact.RefundCompleted)=>(CheckoutState.Cancelling,"ReleaseResources"),
            (CheckoutState.Cancelling,CheckoutFact.ResourcesReleased)=>(CheckoutState.Cancelled,"OrderCancelled"),
            _=>(State,(string?)null)
        };
        if(transition.Item2 is null)return null;
        if(fact==CheckoutFact.PaymentCaptured)Captured=true;
        State=transition.Item1;Version++;return transition.Item2;
    }
    public string? Expire(DateTimeOffset now)
    {
        if(now<Deadline || State is CheckoutState.Completed or CheckoutState.Cancelled or CheckoutState.Cancelling or CheckoutState.RefundPending or CheckoutState.ManualReview)return null;
        if(State is CheckoutState.Confirmed or CheckoutState.Preparing or CheckoutState.Ready)return null;
        // Unknown payment outcomes are never treated as safely cancelled.
        if(State is CheckoutState.AwaitingPayment or CheckoutState.CapturingPayment){State=CheckoutState.ManualReview;Version++;return "ReconcilePayment";}
        State=Captured?CheckoutState.RefundPending:CheckoutState.Cancelling;Version++;return Captured?"RefundPayment":flow==PaymentFlow.Immediate?"ReleaseResources":"VoidPaymentAndReleaseResources";
    }
}
