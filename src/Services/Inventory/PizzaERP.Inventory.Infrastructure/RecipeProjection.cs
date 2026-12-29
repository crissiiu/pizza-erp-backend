using System.Text.Json;
using Microsoft.Data.SqlClient;
using PizzaERP.Inventory.Application;
using PizzaERP.Messaging.Kafka;
namespace PizzaERP.Inventory.Infrastructure;
public sealed record RecipeIngredient(int IngredientId,decimal Quantity,string Unit);
public sealed record RecipeSnapshot(int ProductId,int VariantId,Guid RecipeVersion,bool IsDeleted,IReadOnlyList<RecipeIngredient> Ingredients);
public sealed class RecipeProjection : IMessageHandler
{
    public async Task HandleAsync(SqlConnection connection,SqlTransaction transaction,IntegrationMessage message,CancellationToken token)
    {
        // Catalog topic contains product and price events as well; they have no stock effect.
        if(message.Type is "ProductPublished.v1" or "PriceChanged.v1")return;
        if(message.Type!="RecipePublished.v1")throw new InvalidDataException("Unsupported Catalog event.");
        RecipeSnapshot recipe;
        try
        {
            foreach(var field in new[]{"productId","variantId","recipeVersion","isDeleted","ingredients"})
                if(!message.Payload.TryGetProperty(field,out _))throw new InvalidDataException("Incomplete recipe.");
            recipe=message.Payload.Deserialize<RecipeSnapshot>(IntegrationMessage.Json)??throw new InvalidDataException("Missing recipe.");
            if(recipe.ProductId<=0 || recipe.VariantId<=0 || recipe.RecipeVersion==Guid.Empty || recipe.Ingredients is null || recipe.Ingredients.Count>1000
                || (!recipe.IsDeleted && recipe.Ingredients.Count==0) || message.AggregateId!=Guid.Parse($"00000000-0000-0000-0000-{recipe.ProductId:x12}"))throw new InvalidDataException("Invalid recipe identity/items.");
            recipe=recipe with {Ingredients=recipe.Ingredients.Select(i=>
            {
                IngredientIdentity.FromCatalog(i.IngredientId);var normalized=IngredientUnits.Normalize(i.Unit,i.Quantity);
                return new RecipeIngredient(i.IngredientId,normalized.Quantity,normalized.Unit);
            }).OrderBy(i=>i.IngredientId).ToArray()};
            if(recipe.Ingredients.Select(x=>x.IngredientId).Distinct().Count()!=recipe.Ingredients.Count)throw new InvalidDataException("Duplicate recipe ingredient.");
        }
        catch(Exception e)when(e is JsonException or ArgumentException or InvalidOperationException or OverflowException)
        {throw new InvalidDataException("Malformed recipe.",e);}
        var body=SqlStockReservationRepository.Json(recipe);
        await using(var head=SqlStockReservationRepository.Command(connection,transaction,"SELECT ProductId,SourceVersion,Snapshot FROM Inventory.RecipeHeads WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND VariantId=@v",("@t",message.TenantId),("@v",recipe.VariantId)))
        {
            await using var r=await head.ExecuteReaderAsync(token);
            if(await r.ReadAsync(token))
            {
                if(r.GetInt32(0)!=recipe.ProductId)throw new InvalidDataException("Variant owner conflict.");
                if(r.GetInt64(1)>message.AggregateVersion)return;
                if(r.GetInt64(1)==message.AggregateVersion)
                {
                    if(r.GetString(2)!=body)throw new InvalidDataException("Conflicting recipe at same source version.");return;
                }
            }
        }
        await using(var existing=SqlStockReservationRepository.Command(connection,transaction,"SELECT Snapshot FROM Inventory.Recipes WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND VariantId=@v AND RecipeVersion=@rv",("@t",message.TenantId),("@v",recipe.VariantId),("@rv",recipe.RecipeVersion)))
        {
            var previous=await existing.ExecuteScalarAsync(token);
            if(previous is string saved && saved!=body)throw new InvalidDataException("RecipeVersion reused with different contents.");
            if(previous is null)
            {
                await using var insert=SqlStockReservationRepository.Command(connection,transaction,"INSERT Inventory.Recipes VALUES(@t,@v,@rv,@p,@version,@body,@deleted)",("@t",message.TenantId),("@v",recipe.VariantId),("@rv",recipe.RecipeVersion),("@p",recipe.ProductId),("@version",message.AggregateVersion),("@body",body),("@deleted",recipe.IsDeleted));await insert.ExecuteNonQueryAsync(token);
            }
        }
        foreach(var i in recipe.Ingredients)
            await SqlStockReservationRepository.EnsureUnit(connection,transaction,message.TenantId,IngredientIdentity.FromCatalog(i.IngredientId),i.Unit,token);
        await using var cmd=SqlStockReservationRepository.Command(connection,transaction,"UPDATE Inventory.RecipeHeads SET ProductId=@p,SourceVersion=@version,RecipeVersion=@rv,Snapshot=@body,IsDeleted=@deleted WHERE TenantId=@t AND VariantId=@v; IF @@ROWCOUNT=0 INSERT Inventory.RecipeHeads VALUES(@t,@v,@p,@version,@rv,@body,@deleted)",("@t",message.TenantId),("@v",recipe.VariantId),("@p",recipe.ProductId),("@version",message.AggregateVersion),("@rv",recipe.RecipeVersion),("@body",body),("@deleted",recipe.IsDeleted));await cmd.ExecuteNonQueryAsync(token);
    }
}
