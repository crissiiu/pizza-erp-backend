namespace PizzaERP.Promotion.Domain;
public sealed class Voucher
{
    public string Code { get; }
    public int Limit { get; }
    public decimal Discount { get; }
    private readonly Dictionary<Guid,bool> reservations=new();
    public Voucher(string code,int limit,decimal discount){if(string.IsNullOrWhiteSpace(code) || limit<1 || discount<0)throw new ArgumentException("Invalid voucher.");Code=code.Trim().ToUpperInvariant();Limit=limit;Discount=discount;}
    public bool Reserve(Guid orderId){if(orderId==Guid.Empty)throw new ArgumentException("Order required.");if(reservations.ContainsKey(orderId))return false;if(reservations.Count>=Limit)throw new InvalidOperationException("Voucher exhausted.");reservations.Add(orderId,false);return true;}
    public void Confirm(Guid orderId){if(!reservations.ContainsKey(orderId))throw new InvalidOperationException("Reservation required.");reservations[orderId]=true;}
    public bool Release(Guid orderId){if(!reservations.TryGetValue(orderId,out var confirmed))return false;if(confirmed)throw new InvalidOperationException("Committed redemptions need explicit reversal policy.");return reservations.Remove(orderId);}
}
