using PizzaERP.Store.Domain;
using Xunit;
public sealed class DomainTests
{
 [Fact] public void ClosedStoreDoesNotAcceptOrders(){var s=new Branch(Guid.NewGuid(),Guid.NewGuid(),"Branch","UTC");Assert.Throws<InvalidOperationException>(()=>s.RequireOpen());s.SetOpen(true);s.RequireOpen();Assert.False(s.SetOpen(true));}
 [Fact] public void TenantIsRequired(){Assert.Throws<ArgumentException>(()=>new Branch(Guid.NewGuid(),Guid.Empty,"Branch","UTC"));}
}
