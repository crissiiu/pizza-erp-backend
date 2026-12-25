namespace PizzaERP.Customer.Domain;
public sealed class LoyaltyAccount
{
    public Guid CustomerId { get; }
    public long Balance { get; private set; }
    private readonly Dictionary<Guid,(long Points,bool Reversed)> entries=new();
    public LoyaltyAccount(Guid customerId){if(customerId==Guid.Empty)throw new ArgumentException("Customer required.");CustomerId=customerId;}
    public bool Credit(Guid orderId,long points){if(orderId==Guid.Empty || points<0)throw new ArgumentException("Invalid credit.");if(entries.TryGetValue(orderId,out var old)){if(old.Points!=points)throw new InvalidOperationException("Conflicting credit.");return false;}entries.Add(orderId,(points,false));Balance+=points;return true;}
    public bool Reverse(Guid orderId){if(!entries.TryGetValue(orderId,out var entry) || entry.Reversed)return false;entries[orderId]=(entry.Points,true);Balance-=entry.Points;return true;}
}
