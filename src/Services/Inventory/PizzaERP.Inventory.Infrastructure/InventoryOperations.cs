using System.Text.Json;
using Microsoft.Data.SqlClient;
using PizzaERP.Inventory.Application;
using PizzaERP.Messaging.Kafka;
namespace PizzaERP.Inventory.Infrastructure;
public sealed partial class SqlStockReservationRepository
{
    private static async Task CheckStore(SqlConnection c,SqlTransaction? tx,InventoryActor actor,Guid store,CancellationToken token)
    {
        actor.Demand(store);
        await using var cmd=Command(c,tx,"SELECT StoreNumber FROM Inventory.StoreScopes WITH(HOLDLOCK) WHERE TenantId=@t AND StoreId=@s",("@t",actor.TenantId),("@s",store));
        if(await cmd.ExecuteScalarAsync(token) is not int number || (!actor.AllStores && !actor.Stores.Contains(number)))throw new InventoryFault(404,"store_not_found");
    }
    internal static async Task EnsureUnit(SqlConnection c,SqlTransaction tx,Guid tenant,Guid ingredient,string unit,CancellationToken token)
    {
        await using var check=Command(c,tx,"SELECT Unit FROM Inventory.Ingredients WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND IngredientId=@i",("@t",tenant),("@i",ingredient));
        var current=await check.ExecuteScalarAsync(token);
        if(current is string previous && previous!=unit)throw new InvalidDataException("Ingredient base unit conflict; conversion review required.");
        if(current is null){await using var insert=Command(c,tx,"INSERT Inventory.Ingredients VALUES(@t,@i,@u)",("@t",tenant),("@i",ingredient),("@u",unit));await insert.ExecuteNonQueryAsync(token);}
    }
    public Task ReceiveAsync(InventoryActor actor,Guid store,ReceiptInput input,CancellationToken token=default)
    {
        actor.Demand(store);var id=IngredientIdentity.FromCatalog(input.IngredientId);var normalized=IngredientUnits.Normalize(input.Unit,input.Quantity);
        return Run(async(c,tx)=>{await CheckStore(c,tx,actor,store,token);await EnsureUnit(c,tx,actor.TenantId,id,normalized.Unit,token);await Receive(c,tx,actor.TenantId,store,id,input.ReceiptId,normalized.Quantity,token);return true;},token);
    }
    public Task<bool> ReserveRecipesAsync(InventoryActor actor,ReserveInput input,CancellationToken token=default)
    {
        actor.Demand(input.StoreId);return Run(async(c,tx)=>{await CheckStore(c,tx,actor,input.StoreId,token);return await ReserveRecipes(c,tx,actor.TenantId,input,null,token);},token);
    }
    internal static async Task<bool> ReserveRecipes(SqlConnection c,SqlTransaction tx,Guid tenant,ReserveInput input,IntegrationMessage? source,CancellationToken token)
    {
        if(input.Lines is null || input.Lines.Count is <1 or >100 || input.Lines.Any(l=>l.VariantId<=0 || l.RecipeVersion==Guid.Empty || l.Quantity is <1 or >10000))throw new ArgumentException("Invalid order lines.");
        var lines=input.Lines.GroupBy(x=>(x.VariantId,x.RecipeVersion)).Select(g=>new RecipeLine(g.Key.VariantId,g.Key.RecipeVersion,checked(g.Sum(x=>x.Quantity)))).OrderBy(x=>x.VariantId).ThenBy(x=>x.RecipeVersion).ToArray();
        var fingerprint=Hash(input with {Lines=lines});
        // Retry must retain its original result even if recipe projection changed after the first attempt.
        await using(var existing=Command(c,tx,"SELECT Fingerprint,Status FROM Inventory.Reservations WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND OrderId=@o",("@t",tenant),("@o",input.OrderId)))
        {
            await using var r=await existing.ExecuteReaderAsync(token);
            if(await r.ReadAsync(token))
            {
                if(r.IsDBNull(0)||r.GetString(0)!=fingerprint)throw new InventoryFault(409,"reservation_conflict");return r.GetString(1) is "Held" or "Committed";
            }
        }
        var quantities=new Dictionary<Guid,decimal>(); string? reason=null;
        await using(var scope=Command(c,tx,"SELECT 1 FROM Inventory.StoreScopes WITH(HOLDLOCK) WHERE TenantId=@t AND StoreId=@s",("@t",tenant),("@s",input.StoreId)))
            if(await scope.ExecuteScalarAsync(token) is null)reason="store_projection_missing";
        foreach(var line in lines)
        {
            await using var cmd=Command(c,tx,"SELECT r.Snapshot,h.IsDeleted FROM Inventory.Recipes r WITH(HOLDLOCK) JOIN Inventory.RecipeHeads h WITH(HOLDLOCK) ON h.TenantId=r.TenantId AND h.VariantId=r.VariantId WHERE r.TenantId=@t AND r.VariantId=@v AND r.RecipeVersion=@rv",("@t",tenant),("@v",line.VariantId),("@rv",line.RecipeVersion));
            await using var reader=await cmd.ExecuteReaderAsync(token);
            if(!await reader.ReadAsync(token)){reason="recipe_missing";continue;}
            var recipe=JsonSerializer.Deserialize<RecipeSnapshot>(reader.GetString(0),IntegrationMessage.Json)!;
            if(reader.GetBoolean(1)||recipe.IsDeleted){reason="recipe_deleted";continue;}
            foreach(var item in recipe.Ingredients)
            {
                var id=IngredientIdentity.FromCatalog(item.IngredientId);var total=checked(item.Quantity*line.Quantity+quantities.GetValueOrDefault(id));
                if(total>IngredientUnits.Maximum || decimal.Round(total,4)!=total)throw new ArgumentException("Recipe quantity overflow.");quantities[id]=total;
            }
        }
        var request=new ReservationRequest(tenant,input.StoreId,input.OrderId,input.ExpiresAt,quantities.Select(x=>new IngredientQuantity(x.Key,x.Value)).ToArray());
        return await Reserve(c,tx,request,fingerprint,reason,source,token);
    }
    public async Task<ReservationView> GetReservationAsync(InventoryActor actor,Guid store,Guid order,CancellationToken token=default)
    {
        actor.Demand(store);await using var c=await messages.OpenAsync(token);await CheckStore(c,null,actor,store,token);
        await using var cmd=Command(c,null,"SELECT ExpiresAt,Status,Reason,Items FROM Inventory.Reservations WHERE TenantId=@t AND StoreId=@s AND OrderId=@o",("@t",actor.TenantId),("@s",store),("@o",order));
        await using var r=await cmd.ExecuteReaderAsync(token);if(!await r.ReadAsync(token))throw new InventoryFault(404,"reservation_missing");
        return new(store,order,r.GetDateTimeOffset(0),r.GetString(1),r.IsDBNull(2)?null:r.GetString(2),r.GetString(3));
    }
    public Task<bool> TransitionAsync(InventoryActor actor,Guid store,Guid order,bool commit,CancellationToken token=default)
    {
        actor.Demand(store);if(order==Guid.Empty)throw new ArgumentException("Order required.");
        return Run(async(c,tx)=>{await CheckStore(c,tx,actor,store,token);return await Transition(c,tx,actor.TenantId,order,commit?"Committed":"Released",null,null,token,store);},token);
    }
    public async Task<IReadOnlyList<StockBalance>> GetStockAsync(InventoryActor actor,Guid store,int take=100,CancellationToken token=default)
    {
        actor.Demand(store);if(take is <1 or >500)throw new ArgumentException("Invalid page size.");await using var c=await messages.OpenAsync(token);await CheckStore(c,null,actor,store,token);
        await using var cmd=Command(c,null,"SELECT TOP(@take) IngredientId,OnHand,Reserved FROM Inventory.Stock WHERE TenantId=@t AND StoreId=@s ORDER BY IngredientId",("@take",take),("@t",actor.TenantId),("@s",store));
        await using var r=await cmd.ExecuteReaderAsync(token);var result=new List<StockBalance>();while(await r.ReadAsync(token))result.Add(new(r.GetGuid(0),r.GetDecimal(1),r.GetDecimal(2)));return result;
    }
    public async Task<IReadOnlyList<LedgerEntry>> GetLedgerAsync(InventoryActor actor,Guid store,long after=0,int take=100,CancellationToken token=default)
    {
        actor.Demand(store);if(after<0 || take is <1 or >500)throw new ArgumentException("Invalid page.");await using var c=await messages.OpenAsync(token);await CheckStore(c,null,actor,store,token);
        await using var cmd=Command(c,null,"SELECT TOP(@take) Id,IngredientId,ReferenceId,Kind,OnHandDelta,ReservedDelta,CreatedAt FROM Inventory.Ledger WHERE TenantId=@t AND StoreId=@s AND Id>@after ORDER BY Id",("@take",take),("@t",actor.TenantId),("@s",store),("@after",after));
        await using var r=await cmd.ExecuteReaderAsync(token);var result=new List<LedgerEntry>();while(await r.ReadAsync(token))result.Add(new(r.GetInt64(0),r.GetGuid(1),r.GetGuid(2),r.GetString(3),r.GetDecimal(4),r.GetDecimal(5),r.GetDateTimeOffset(6)));return result;
    }
    public async Task<int> ExpireBatchAsync(int batch=100,CancellationToken token=default)
    {
        if(batch is <1 or >500)throw new ArgumentException("Invalid batch.");
        var due=new List<(Guid Tenant,Guid Order)>();
        await using(var c=await messages.OpenAsync(token))
        {
            await using var cmd=Command(c,null,"SELECT TOP(@batch) TenantId,OrderId FROM Inventory.Reservations WITH(INDEX(IX_ReservationExpiry)) WHERE Status=N'Held' AND ExpiresAt<=SYSUTCDATETIME() ORDER BY ExpiresAt,TenantId,OrderId",("@batch",batch));
            await using var r=await cmd.ExecuteReaderAsync(token);while(await r.ReadAsync(token))due.Add((r.GetGuid(0),r.GetGuid(1)));
        }
        // One transaction per reservation, not per batch. A crash leaves remaining Held rows discoverable.
        // Multiple workers may discover the same row; the transition lock/state gate permits one effect.
        var changed=0;
        foreach(var item in due)
            if(await Run((c,tx)=>Transition(c,tx,item.Tenant,item.Order,"Expired",null,null,token),token))changed++;
        return changed;
    }
}
