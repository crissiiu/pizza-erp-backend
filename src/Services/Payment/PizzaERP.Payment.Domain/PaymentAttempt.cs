namespace PizzaERP.Payment.Domain;
public enum PaymentState { Pending,Authorized,Unknown,Captured,Voided,RefundPending,Refunded,Failed }
public sealed class PaymentAttempt
{
    public Guid Id { get; }
    public string ProviderKey => Id.ToString("N");
    public decimal Amount { get; }
    public string Currency { get; }
    public PaymentState State { get; private set; }=PaymentState.Pending;
    public PaymentAttempt(Guid id,decimal amount,string currency){if(id==Guid.Empty || amount<=0 || currency.Length!=3)throw new ArgumentException("Invalid payment.");Id=id;Amount=amount;Currency=currency.ToUpperInvariant();}
    public void Authorized(){if(State==PaymentState.Authorized)return;if(State is not (PaymentState.Pending or PaymentState.Unknown))throw new InvalidOperationException("Cannot authorize.");State=PaymentState.Authorized;}
    public void Unknown(){if(State is PaymentState.Captured or PaymentState.Refunded)return;State=PaymentState.Unknown;}
    public bool Capture(){if(State==PaymentState.Captured)return false;if(State!=PaymentState.Authorized)throw new InvalidOperationException("Authorization required.");State=PaymentState.Captured;return true;}
    public void Void(){if(State==PaymentState.Voided)return;if(State!=PaymentState.Authorized)throw new InvalidOperationException("Cannot void captured or unknown payment.");State=PaymentState.Voided;}
    public void RequestRefund(){if(State==PaymentState.RefundPending || State==PaymentState.Refunded)return;if(State!=PaymentState.Captured)throw new InvalidOperationException("Capture required.");State=PaymentState.RefundPending;}
    public void RefundCompleted(){if(State==PaymentState.Refunded)return;if(State!=PaymentState.RefundPending)throw new InvalidOperationException("Refund request missing.");State=PaymentState.Refunded;}
}
