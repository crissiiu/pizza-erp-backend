using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using PizzaERP.Inventory.Application;
using PizzaERP.Messaging.Kafka;
namespace PizzaERP.Inventory.Infrastructure;

public sealed partial class SqlStockReservationRepository(MessageStore messages) : IStockReservationRepository
{
    public const string EventTopic = "pizza.inventory.events.v1";
    public async Task InitializeAsync(CancellationToken token = default)
    {
        await using var c = await messages.OpenAsync(token);
        // Kept only for existing isolated test fixtures. Runtime uses the explicit CLI migrator.
        if (!c.Database.StartsWith("PizzaERP_StockTest_", StringComparison.Ordinal) && !c.Database.StartsWith("PizzaERP_InventoryTest_", StringComparison.Ordinal)) throw new InvalidOperationException("Use explicit Inventory migrator.");
        await messages.InitializeAsync(token);
        await InventoryDatabase.ApplyAsync(c,token);
    }
    internal static string Json<T>(T value) => JsonSerializer.Serialize(value, IntegrationMessage.Json);
    internal static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Json(value))));
    internal static SqlCommand Command(SqlConnection c, SqlTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var cmd = new SqlCommand(sql, c, tx);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }
    private async Task<T> Run<T>(Func<SqlConnection, SqlTransaction, Task<T>> action, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var c = await messages.OpenAsync(token);
                await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable, token);
                var result = await action(c, tx); await tx.CommitAsync(token); return result;
            }
            catch (SqlException e) when (e.Number == 1205 && attempt < 3) { await Task.Delay(30 * (attempt + 1), token); }
        }
    }
    internal static async Task Ledger(SqlConnection c, SqlTransaction tx, Guid tenant, Guid store, Guid ingredient, Guid reference, string kind, decimal onHand, decimal reserved, CancellationToken token)
    {
        await using var cmd = Command(c, tx, "INSERT Inventory.Ledger(TenantId,StoreId,IngredientId,ReferenceId,Kind,OnHandDelta,ReservedDelta) VALUES(@t,@s,@i,@r,@k,@o,@q)", ("@t",tenant),("@s",store),("@i",ingredient),("@r",reference),("@k",kind),("@o",onHand),("@q",reserved));
        await cmd.ExecuteNonQueryAsync(token);
    }
    public async Task ReceiveAsync(Guid tenantId, Guid storeId, Guid ingredientId, Guid receiptId, decimal quantity, CancellationToken token)
        => await Run(async (c, tx) => { await Receive(c, tx, tenantId, storeId, ingredientId, receiptId, quantity, token); return true; }, token);
    internal static async Task Receive(SqlConnection c, SqlTransaction tx, Guid tenant, Guid store, Guid ingredient, Guid receipt, decimal quantity, CancellationToken token)
    {
        if (new[] {tenant,store,ingredient,receipt}.Any(x => x == Guid.Empty) || quantity <= 0 || quantity > IngredientUnits.Maximum || decimal.Round(quantity,4) != quantity) throw new ArgumentException("Invalid receipt.");
        await using (var check = Command(c, tx, "SELECT StoreId,IngredientId,Quantity FROM Inventory.Receipts WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND ReceiptId=@r",("@t",tenant),("@r",receipt)))
        {
            await using var r = await check.ExecuteReaderAsync(token);
            if (await r.ReadAsync(token))
            {
                if (r.GetGuid(0) != store || r.GetGuid(1) != ingredient || r.GetDecimal(2) != quantity) throw new InventoryFault(409,"receipt_conflict");
                return;
            }
        }
        await using(var balance=Command(c,tx,"SELECT OnHand FROM Inventory.Stock WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND StoreId=@s AND IngredientId=@i",("@t",tenant),("@s",store),("@i",ingredient)))
            if(await balance.ExecuteScalarAsync(token) is decimal onHand && onHand+quantity>IngredientUnits.Maximum)throw new ArgumentException("Stock balance exceeds precision.");
        await using (var cmd = Command(c, tx, "UPDATE Inventory.Stock WITH(UPDLOCK,HOLDLOCK) SET OnHand=OnHand+@q WHERE TenantId=@t AND StoreId=@s AND IngredientId=@i; IF @@ROWCOUNT=0 INSERT Inventory.Stock VALUES(@t,@s,@i,@q,0); INSERT Inventory.Receipts VALUES(@t,@r,@s,@i,@q);",("@t",tenant),("@s",store),("@i",ingredient),("@r",receipt),("@q",quantity))) await cmd.ExecuteNonQueryAsync(token);
        await Ledger(c, tx, tenant, store, ingredient, receipt, "Received", quantity, 0, token);
        await MessageStore.EnqueueAsync(c, tx, EventTopic, IntegrationMessage.Create("InventoryReceived.v1", tenant, receipt, 1, new {storeId=store,ingredientId=ingredient,quantity}), token);
    }
    public Task<bool> ReserveAsync(ReservationRequest request, CancellationToken token) => Run((c,tx) => Reserve(c,tx,request,Hash(request with { Items = request.Items.OrderBy(i=>i.IngredientId).ToArray() }),null,null,token),token);
    internal static async Task<bool> Reserve(SqlConnection c, SqlTransaction tx, ReservationRequest request, string fingerprint, string? rejection, IntegrationMessage? source, CancellationToken token)
    {
        if (new[] {request.TenantId,request.StoreId,request.OrderId}.Any(x=>x==Guid.Empty) || request.Items.Count>1000 || (request.Items.Count==0 && rejection is null) || request.Items.Any(x=>x.IngredientId==Guid.Empty || x.Quantity<=0 || x.Quantity>IngredientUnits.Maximum || decimal.Round(x.Quantity,4)!=x.Quantity)) throw new ArgumentException("Invalid reservation.");
        await using (var check = Command(c,tx,"SELECT Fingerprint,Status FROM Inventory.Reservations WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND OrderId=@o",("@t",request.TenantId),("@o",request.OrderId)))
        {
            await using var r=await check.ExecuteReaderAsync(token);
            if(await r.ReadAsync(token))
            {
                if(r.IsDBNull(0) || r.GetString(0)!=fingerprint) throw new InventoryFault(409,"reservation_conflict");
                return r.GetString(1) is "Held" or "Committed";
            }
        }
        var items=request.Items.GroupBy(x=>x.IngredientId).Select(x=>new IngredientQuantity(x.Key,x.Sum(q=>q.Quantity))).OrderBy(x=>x.IngredientId).ToArray();
        if(items.Any(x=>x.Quantity>IngredientUnits.Maximum))throw new ArgumentException("Quantity overflow.");
        var now=await DatabaseNow(c,tx,token);
        if(request.ExpiresAt<=now) rejection="reservation_expired";
        if(request.ExpiresAt>now.AddMinutes(30)) throw new ArgumentException("Maximum reservation TTL is 30 minutes.");
        if(rejection is null) foreach(var item in items)
        {
            await using var cmd=Command(c,tx,"SELECT OnHand-Reserved FROM Inventory.Stock WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND StoreId=@s AND IngredientId=@i",("@t",request.TenantId),("@s",request.StoreId),("@i",item.IngredientId));
            if(await cmd.ExecuteScalarAsync(token) is not decimal available || available<item.Quantity) rejection="insufficient_stock";
        }
        if(rejection is null) foreach(var item in items)
        {
            await using var cmd=Command(c,tx,"UPDATE Inventory.Stock SET Reserved=Reserved+@q WHERE TenantId=@t AND StoreId=@s AND IngredientId=@i",("@t",request.TenantId),("@s",request.StoreId),("@i",item.IngredientId),("@q",item.Quantity)); await cmd.ExecuteNonQueryAsync(token);
            await Ledger(c,tx,request.TenantId,request.StoreId,item.IngredientId,request.OrderId,"Held",0,item.Quantity,token);
        }
        await using(var insert=Command(c,tx,"INSERT Inventory.Reservations(TenantId,OrderId,StoreId,ExpiresAt,Status,Items,Fingerprint,Reason) VALUES(@t,@o,@s,@e,@state,@items,@f,@r)",("@t",request.TenantId),("@o",request.OrderId),("@s",request.StoreId),("@e",request.ExpiresAt),("@state",rejection is null?"Held":"Rejected"),("@items",Json(items)),("@f",fingerprint),("@r",rejection))) await insert.ExecuteNonQueryAsync(token);
        await Emit(c,tx,request.TenantId,request.OrderId,1,rejection is null?"InventoryReserved":"InventoryRejected",new{request.StoreId,request.ExpiresAt,reason=rejection},source,token);
        return rejection is null;
    }
    internal static Task Emit<T>(SqlConnection c,SqlTransaction tx,Guid tenant,Guid order,long version,string type,T payload,IntegrationMessage? source,CancellationToken token)
        => MessageStore.EnqueueAsync(c,tx,EventTopic,IntegrationMessage.Create(type,tenant,order,version,payload,source?.CorrelationId,source?.MessageId),token);
    internal static async Task<DateTimeOffset> DatabaseNow(SqlConnection c,SqlTransaction tx,CancellationToken token)
    {
        await using var cmd=Command(c,tx,"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(),'+00:00')");return (DateTimeOffset)(await cmd.ExecuteScalarAsync(token))!;
    }
    public Task<bool> CommitAsync(Guid tenantId,Guid orderId,DateTimeOffset now,CancellationToken token)=>Run((c,tx)=>Transition(c,tx,tenantId,orderId,"Committed",now,null,token),token);
    public Task<bool> ReleaseAsync(Guid tenantId,Guid orderId,CancellationToken token)=>Run((c,tx)=>Transition(c,tx,tenantId,orderId,"Released",null,null,token),token);
    public Task<bool> ExpireAsync(Guid tenantId,Guid orderId,DateTimeOffset now,CancellationToken token)=>Run((c,tx)=>Transition(c,tx,tenantId,orderId,"Expired",now,null,token),token);
    internal static async Task<bool> Transition(SqlConnection c,SqlTransaction tx,Guid tenant,Guid order,string state,DateTimeOffset? now,IntegrationMessage? source,CancellationToken token,Guid? expectedStore=null)
    {
        Guid store; DateTimeOffset expiry; string current,json;
        await using(var check=Command(c,tx,"SELECT StoreId,ExpiresAt,Status,Items FROM Inventory.Reservations WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND OrderId=@o",("@t",tenant),("@o",order)))
        {
            await using var r=await check.ExecuteReaderAsync(token); if(!await r.ReadAsync(token))throw new InventoryFault(404,"reservation_missing");
            store=r.GetGuid(0);expiry=r.GetDateTimeOffset(1);current=r.GetString(2);json=r.GetString(3);
        }
        if(expectedStore is not null && expectedStore!=store)throw new InventoryFault(404,"reservation_missing");
        if(current==state)return false;
        if(state=="Expired" && current!="Held")return false;
        if(current!="Held")throw new InvalidOperationException("Cannot change a completed reservation.");
        now ??= await DatabaseNow(c,tx,token);
        if(state=="Committed" && now>=expiry)throw new InvalidOperationException("Reservation expired.");
        if(state=="Expired" && now<expiry)return false;
        foreach(var item in JsonSerializer.Deserialize<IngredientQuantity[]>(json,IntegrationMessage.Json)!.OrderBy(x=>x.IngredientId))
        {
            var consume=state=="Committed"?item.Quantity:0;
            await using var cmd=Command(c,tx,"UPDATE Inventory.Stock SET Reserved=Reserved-@q,OnHand=OnHand-@consume WHERE TenantId=@t AND StoreId=@s AND IngredientId=@i",("@t",tenant),("@s",store),("@i",item.IngredientId),("@q",item.Quantity),("@consume",consume));await cmd.ExecuteNonQueryAsync(token);
            await Ledger(c,tx,tenant,store,item.IngredientId,order,state,-consume,-item.Quantity,token);
        }
        await using(var cmd=Command(c,tx,"UPDATE Inventory.Reservations SET Status=@state WHERE TenantId=@t AND OrderId=@o",("@t",tenant),("@o",order),("@state",state)))await cmd.ExecuteNonQueryAsync(token);
        await Emit(c,tx,tenant,order,2,"Inventory"+state,new{storeId=store,items=JsonSerializer.Deserialize<IngredientQuantity[]>(json,IntegrationMessage.Json)},source,token);return true;
    }
}
