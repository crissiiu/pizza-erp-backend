namespace PizzaERP.Store.Domain;
public sealed class Branch
{
    public Guid Id { get; }
    public Guid TenantId { get; }
    public string Name { get; }
    public string TimeZoneId { get; }
    public bool IsOpen { get; private set; }
    public Branch(Guid id,Guid tenantId,string name,string timeZoneId){if(id==Guid.Empty || tenantId==Guid.Empty || string.IsNullOrWhiteSpace(name))throw new ArgumentException("Invalid branch.");_ = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);Id=id;TenantId=tenantId;Name=name.Trim();TimeZoneId=timeZoneId;}
    public bool SetOpen(bool value){if(IsOpen==value)return false;IsOpen=value;return true;}
    public void RequireOpen(){if(!IsOpen)throw new InvalidOperationException("Store is closed.");}
}
