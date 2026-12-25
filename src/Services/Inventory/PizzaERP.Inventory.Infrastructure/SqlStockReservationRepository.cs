using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using PizzaERP.Inventory.Application;
using PizzaERP.Messaging.Kafka;
namespace PizzaERP.Inventory.Infrastructure;
public sealed class SqlStockReservationRepository(MessageStore messages):IStockReservationRepository
{
 public async Task InitializeAsync(CancellationToken token=default)
 {
  await messages.InitializeAsync(token);await using var c=await messages.OpenAsync(token);await using var cmd=c.CreateCommand();cmd.CommandText="""
   IF SCHEMA_ID('Inventory') IS NULL EXEC('CREATE SCHEMA Inventory');
   IF OBJECT_ID('Inventory.Stock') IS NULL CREATE TABLE Inventory.Stock(TenantId uniqueidentifier NOT NULL,StoreId uniqueidentifier NOT NULL,IngredientId uniqueidentifier NOT NULL,OnHand decimal(18,4) NOT NULL,Reserved decimal(18,4) NOT NULL DEFAULT 0,PRIMARY KEY(TenantId,StoreId,IngredientId),CHECK(OnHand>=Reserved AND Reserved>=0));
   IF OBJECT_ID('Inventory.Receipts') IS NULL CREATE TABLE Inventory.Receipts(TenantId uniqueidentifier NOT NULL,ReceiptId uniqueidentifier NOT NULL,StoreId uniqueidentifier NOT NULL,IngredientId uniqueidentifier NOT NULL,Quantity decimal(18,4) NOT NULL,PRIMARY KEY(TenantId,ReceiptId));
   IF OBJECT_ID('Inventory.Reservations') IS NULL CREATE TABLE Inventory.Reservations(TenantId uniqueidentifier NOT NULL,OrderId uniqueidentifier NOT NULL,StoreId uniqueidentifier NOT NULL,ExpiresAt datetimeoffset NOT NULL,Status nvarchar(20) NOT NULL,Items nvarchar(max) NOT NULL,PRIMARY KEY(TenantId,OrderId));
   """;await cmd.ExecuteNonQueryAsync(token);
 }
 public async Task ReceiveAsync(Guid tenantId,Guid storeId,Guid ingredientId,Guid receiptId,decimal quantity,CancellationToken token)
 {
  if(new[]{tenantId,storeId,ingredientId,receiptId}.Any(x=>x==Guid.Empty)||quantity<=0 || decimal.Round(quantity,4)!=quantity)throw new ArgumentException("Invalid receipt.");
  await using var c=await messages.OpenAsync(token);await using var tx=(SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable,token);
  await using(var check=new SqlCommand("SELECT StoreId,IngredientId,Quantity FROM Inventory.Receipts WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND ReceiptId=@r",c,tx))
  {
   check.Parameters.AddWithValue("@t",tenantId);check.Parameters.AddWithValue("@r",receiptId);await using var reader=await check.ExecuteReaderAsync(token);
   if(await reader.ReadAsync(token)){if(reader.GetGuid(0)!=storeId || reader.GetGuid(1)!=ingredientId || reader.GetDecimal(2)!=quantity)throw new InvalidOperationException("Conflicting receipt.");await reader.DisposeAsync();await tx.CommitAsync(token);return;}
  }
  await using(var cmd=new SqlCommand("""
    UPDATE Inventory.Stock WITH(UPDLOCK,HOLDLOCK) SET OnHand=OnHand+@q WHERE TenantId=@t AND StoreId=@s AND IngredientId=@i;
    IF @@ROWCOUNT=0 INSERT Inventory.Stock VALUES(@t,@s,@i,@q,0);
    INSERT Inventory.Receipts VALUES(@t,@r,@s,@i,@q);
    """,c,tx)){Add(cmd,tenantId,storeId,ingredientId);cmd.Parameters.AddWithValue("@r",receiptId);cmd.Parameters.AddWithValue("@q",quantity);await cmd.ExecuteNonQueryAsync(token);}
  await tx.CommitAsync(token);
 }
 public async Task<bool> ReserveAsync(ReservationRequest request,CancellationToken token)
 {
  if(new[]{request.TenantId,request.StoreId,request.OrderId}.Any(x=>x==Guid.Empty) || request.Items.Count is <1 or >100 || request.Items.Any(x=>x.IngredientId==Guid.Empty || x.Quantity<=0 || decimal.Round(x.Quantity,4)!=x.Quantity))throw new ArgumentException("Invalid reservation.");
  var items=request.Items.GroupBy(x=>x.IngredientId).Select(x=>new IngredientQuantity(x.Key,x.Sum(q=>q.Quantity))).OrderBy(x=>x.IngredientId).ToArray();
  var json=JsonSerializer.Serialize(items,IntegrationMessage.Json);
  await using var c=await messages.OpenAsync(token);await using var tx=(SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable,token);
  await using(var check=new SqlCommand("SELECT StoreId,Items,Status FROM Inventory.Reservations WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND OrderId=@o",c,tx))
  {
   check.Parameters.AddWithValue("@t",request.TenantId);check.Parameters.AddWithValue("@o",request.OrderId);await using var r=await check.ExecuteReaderAsync(token);
   if(await r.ReadAsync(token)){if(r.GetGuid(0)!=request.StoreId || r.GetString(1)!=json)throw new InvalidOperationException("Conflicting reservation.");var accepted=r.GetString(2) is "Held" or "Committed";await r.DisposeAsync();await tx.CommitAsync(token);return accepted;}
  }
  var enough=request.ExpiresAt>DateTimeOffset.UtcNow;
  foreach(var item in items)
  {
   await using var cmd=new SqlCommand("SELECT OnHand-Reserved FROM Inventory.Stock WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND StoreId=@s AND IngredientId=@i",c,tx);Add(cmd,request.TenantId,request.StoreId,item.IngredientId);
   var available=await cmd.ExecuteScalarAsync(token);if(available is not decimal quantity || quantity<item.Quantity)enough=false;
  }
  if(enough)foreach(var item in items){await using var cmd=new SqlCommand("UPDATE Inventory.Stock SET Reserved=Reserved+@q WHERE TenantId=@t AND StoreId=@s AND IngredientId=@i",c,tx);Add(cmd,request.TenantId,request.StoreId,item.IngredientId);cmd.Parameters.AddWithValue("@q",item.Quantity);await cmd.ExecuteNonQueryAsync(token);}
  await using(var cmd=new SqlCommand("INSERT Inventory.Reservations VALUES(@t,@o,@s,@expires,@state,@items)",c,tx))
  {cmd.Parameters.AddWithValue("@t",request.TenantId);cmd.Parameters.AddWithValue("@o",request.OrderId);cmd.Parameters.AddWithValue("@s",request.StoreId);cmd.Parameters.AddWithValue("@expires",request.ExpiresAt);cmd.Parameters.AddWithValue("@state",enough?"Held":"Rejected");cmd.Parameters.AddWithValue("@items",json);await cmd.ExecuteNonQueryAsync(token);}
  await MessageStore.EnqueueAsync(c,tx,"pizza.inventory.events.v1",IntegrationMessage.Create(enough?"InventoryReserved":"InventoryRejected",request.TenantId,request.OrderId,1,new{request.StoreId,request.ExpiresAt}),token);
  await tx.CommitAsync(token);return enough;
 }
 public Task<bool> CommitAsync(Guid tenantId,Guid orderId,DateTimeOffset now,CancellationToken token)=>TransitionAsync(tenantId,orderId,"Committed",now,token);
 public Task<bool> ReleaseAsync(Guid tenantId,Guid orderId,CancellationToken token)=>TransitionAsync(tenantId,orderId,"Released",DateTimeOffset.UtcNow,token);
 public Task<bool> ExpireAsync(Guid tenantId,Guid orderId,DateTimeOffset now,CancellationToken token)=>TransitionAsync(tenantId,orderId,"Expired",now,token);
 private async Task<bool> TransitionAsync(Guid tenant,Guid order,string state,DateTimeOffset now,CancellationToken token)
 {
  await using var c=await messages.OpenAsync(token);await using var tx=(SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable,token);
  Guid store;DateTimeOffset expiry;string current,json;
  await using(var check=new SqlCommand("SELECT StoreId,ExpiresAt,Status,Items FROM Inventory.Reservations WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND OrderId=@o",c,tx))
  {check.Parameters.AddWithValue("@t",tenant);check.Parameters.AddWithValue("@o",order);await using var r=await check.ExecuteReaderAsync(token);if(!await r.ReadAsync(token)){await r.DisposeAsync();await tx.CommitAsync(token);return false;}store=r.GetGuid(0);expiry=r.GetFieldValue<DateTimeOffset>(1);current=r.GetString(2);json=r.GetString(3);}
  if(current==state){await tx.CommitAsync(token);return false;}
  if(current!="Held")throw new InvalidOperationException("Cannot change a completed reservation.");
  if(state=="Committed" && now>=expiry)throw new InvalidOperationException("Reservation expired.");
  if(state=="Expired" && now<expiry){await tx.CommitAsync(token);return false;}
  var items=JsonSerializer.Deserialize<IngredientQuantity[]>(json,IntegrationMessage.Json)!;
  foreach(var item in items.OrderBy(x=>x.IngredientId))
  {await using var cmd=new SqlCommand("UPDATE Inventory.Stock SET Reserved=Reserved-@q,OnHand=OnHand-@consume WHERE TenantId=@t AND StoreId=@s AND IngredientId=@i",c,tx);Add(cmd,tenant,store,item.IngredientId);cmd.Parameters.AddWithValue("@q",item.Quantity);cmd.Parameters.AddWithValue("@consume",state=="Committed"?item.Quantity:0);await cmd.ExecuteNonQueryAsync(token);}
  await using(var cmd=new SqlCommand("UPDATE Inventory.Reservations SET Status=@state WHERE TenantId=@t AND OrderId=@o",c,tx)){cmd.Parameters.AddWithValue("@t",tenant);cmd.Parameters.AddWithValue("@o",order);cmd.Parameters.AddWithValue("@state",state);await cmd.ExecuteNonQueryAsync(token);}
  await MessageStore.EnqueueAsync(c,tx,"pizza.inventory.events.v1",IntegrationMessage.Create("Inventory"+state,tenant,order,2,new{storeId=store}),token);await tx.CommitAsync(token);return true;
 }
 private static void Add(SqlCommand cmd,Guid tenant,Guid store,Guid ingredient){cmd.Parameters.AddWithValue("@t",tenant);cmd.Parameters.AddWithValue("@s",store);cmd.Parameters.AddWithValue("@i",ingredient);}
}
