namespace PizzaERP.Reporting.Domain;
public sealed class RevenueBucket
{
    public string Currency { get; }
    public decimal Captured { get; private set; }
    public decimal Refunded { get; private set; }
    public decimal Net => Captured-Refunded;
    public RevenueBucket(string currency){if(currency.Length!=3)throw new ArgumentException("Currency required.");Currency=currency.ToUpperInvariant();}
    // Consumer Inbox owns event deduplication; this projection never joins another service DB.
    public void RecordCapture(decimal amount,string currency){Validate(amount,currency);Captured+=amount;}
    public void RecordRefund(decimal amount,string currency){Validate(amount,currency);Refunded+=amount;}
    private void Validate(decimal amount,string currency){if(amount<0 || !string.Equals(Currency,currency,StringComparison.OrdinalIgnoreCase))throw new ArgumentException("Invalid amount or currency.");}
}
