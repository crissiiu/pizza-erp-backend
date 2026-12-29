using System.Text.Json;
using PizzaERP.Messaging.Kafka;
namespace PizzaERP.Inventory.Infrastructure;
public sealed record RecipeBootstrapSnapshot(string SourceDatabase,Guid TenantId,long Watermark,IReadOnlyList<IntegrationMessage> Messages);
public static class RecipeBootstrap
{
    public static async Task ImportAsync(MessageStore store,RecipeBootstrapSnapshot snapshot,CancellationToken token=default)
    {
        if(snapshot.TenantId==Guid.Empty || snapshot.Watermark<0 || snapshot.Messages is null || snapshot.Messages.Count>100000 || string.IsNullOrEmpty(snapshot.SourceDatabase) || !snapshot.SourceDatabase.StartsWith("PizzaERP_Catalog",StringComparison.Ordinal))throw new InvalidDataException("Reviewed Catalog snapshot required.");
        foreach(var message in snapshot.Messages)
        {
            message.Validate();
            if(message.TenantId!=snapshot.TenantId || message.Type!="RecipePublished.v1" || message.AggregateVersion>snapshot.Watermark)throw new InvalidDataException("Snapshot watermark/tenant mismatch.");
        }
        var handler=new RecipeProjection();
        // Each item is durable. An interrupted import can be retried with the same immutable file.
        foreach(var message in snapshot.Messages)await store.ProcessAsync("inventory.recipe-bootstrap.v1",message,handler.HandleAsync,token);
    }
}
