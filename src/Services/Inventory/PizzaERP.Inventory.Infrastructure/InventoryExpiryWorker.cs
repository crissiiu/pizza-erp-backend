using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace PizzaERP.Inventory.Infrastructure;
public sealed record InventoryExpirySettings(int PollMilliseconds=1000,int BatchSize=100);
public sealed class InventoryExpiryWorker(SqlStockReservationRepository repository,InventoryExpirySettings settings,ILogger<InventoryExpiryWorker> logger):BackgroundService
{
    private static readonly System.Diagnostics.Metrics.Meter Meter=new("PizzaERP.Inventory");
    private static readonly System.Diagnostics.Metrics.Counter<long> Expired=Meter.CreateCounter<long>("inventory.reservations.expired");
    private static readonly System.Diagnostics.Metrics.Counter<long> Failures=Meter.CreateCounter<long>("inventory.expiry.failures");
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if(settings.PollMilliseconds is <100 or >60000 || settings.BatchSize is <1 or >500)throw new InvalidOperationException("Invalid expiry configuration.");
        while(!stoppingToken.IsCancellationRequested)
        {
            try{var count=await repository.ExpireBatchAsync(settings.BatchSize,stoppingToken);Expired.Add(count);}
            catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){return;}
            catch(Exception error){Failures.Add(1);logger.LogError(error,"Expiry batch failed; durable reservations remain pending");}
            await Task.Delay(settings.PollMilliseconds,stoppingToken);
        }
    }
}
