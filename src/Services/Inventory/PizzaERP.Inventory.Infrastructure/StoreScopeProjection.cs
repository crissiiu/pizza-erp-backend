using System.Text.Json;
using Microsoft.Data.SqlClient;
using PizzaERP.Messaging.Kafka;
namespace PizzaERP.Inventory.Infrastructure;
// Store remains the owner. This projection only resolves signed StoreNumber grants to stable StoreId.
public sealed class StoreScopeProjection : IMessageHandler
{
    public static readonly string[] Types=["StoreUpdated.v1","StoreOpened.v1","StoreClosed.v1"];
    public async Task HandleAsync(SqlConnection c,SqlTransaction tx,IntegrationMessage message,CancellationToken token)
    {
        Guid id;int number;long version;
        try
        {
            var s=message.Payload.GetProperty("store");id=s.GetProperty("id").GetGuid();number=s.GetProperty("storeNumber").GetInt32();version=s.GetProperty("version").GetInt64();
            if(!Types.Contains(message.Type)||id!=message.AggregateId||s.GetProperty("tenantId").GetGuid()!=message.TenantId||number<=0||version!=message.AggregateVersion)throw new InvalidDataException("Invalid store scope.");
        }
        catch(Exception e)when(e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException){throw new InvalidDataException("Malformed store scope.",e);}
        await using(var check=SqlStockReservationRepository.Command(c,tx,"SELECT StoreNumber,Version FROM Inventory.StoreScopes WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@t AND StoreId=@s",("@t",message.TenantId),("@s",id)))
        {
            await using var r=await check.ExecuteReaderAsync(token);
            if(await r.ReadAsync(token))
            {
                if(r.GetInt32(0)!=number)throw new InvalidDataException("Immutable StoreNumber changed.");
                if(r.GetInt64(1)>=version)return;
            }
        }
        await using var cmd=SqlStockReservationRepository.Command(c,tx,"UPDATE Inventory.StoreScopes SET Version=@v WHERE TenantId=@t AND StoreId=@s; IF @@ROWCOUNT=0 INSERT Inventory.StoreScopes VALUES(@t,@s,@n,@v)",("@t",message.TenantId),("@s",id),("@n",number),("@v",version));await cmd.ExecuteNonQueryAsync(token);
    }
}
