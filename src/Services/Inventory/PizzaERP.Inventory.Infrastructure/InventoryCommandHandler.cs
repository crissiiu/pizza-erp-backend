using System.Text.Json;
using Microsoft.Data.SqlClient;
using PizzaERP.Inventory.Application;
using PizzaERP.Messaging.Kafka;
namespace PizzaERP.Inventory.Infrastructure;
public sealed class InventoryCommandHandler : IMessageHandler
{
    public static readonly string[] Types=["ReserveInventory.v1","CommitInventory.v1","ReleaseInventory.v1"];
    public async Task HandleAsync(SqlConnection c,SqlTransaction tx,IntegrationMessage message,CancellationToken token)
    {
        InventoryCommand input;
        try
        {
            input=message.Payload.Deserialize<InventoryCommand>(IntegrationMessage.Json)??throw new InvalidDataException("Missing command.");
            if(!Types.Contains(message.Type)||input.CommandId==Guid.Empty||input.StoreId==Guid.Empty||input.OrderId==Guid.Empty||input.OrderId!=message.AggregateId)throw new InvalidDataException("Invalid command identity.");
        }
        catch(Exception e)when(e is JsonException or ArgumentException or InvalidOperationException){throw new InvalidDataException("Malformed command.",e);}
        var fingerprint=SqlStockReservationRepository.Hash(new{message.Type,input});
        await using(var check=SqlStockReservationRepository.Command(c,tx,"SELECT Fingerprint FROM Inventory.Commands WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND CommandId=@id",("@t",message.TenantId),("@id",input.CommandId)))
        {
            var previous=await check.ExecuteScalarAsync(token);
            if(previous is string saved){if(saved!=fingerprint)throw new InvalidDataException("Conflicting command ID.");return;}
        }
        if(message.Type=="ReserveInventory.v1")
        {
            if(input.ExpiresAt is null || input.Lines is null)throw new InvalidDataException("Reserve fields required.");
            await SqlStockReservationRepository.ReserveRecipes(c,tx,message.TenantId,new(input.StoreId,input.OrderId,input.ExpiresAt.Value,input.Lines),message,token);
        }
        else
        {
            // Do not mark missing/late/out-of-order commands successful. Bounded retry + parking requires reconciliation.
            await SqlStockReservationRepository.Transition(c,tx,message.TenantId,input.OrderId,message.Type=="CommitInventory.v1"?"Committed":"Released",null,message,token,input.StoreId);
        }
        await using var insert=SqlStockReservationRepository.Command(c,tx,"INSERT Inventory.Commands VALUES(@t,@id,@f)",("@t",message.TenantId),("@id",input.CommandId),("@f",fingerprint));await insert.ExecuteNonQueryAsync(token);
    }
}
