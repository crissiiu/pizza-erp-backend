using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace PizzaERP.Kitchen.Infrastructure;
public sealed class KitchenExpiryWorker(KitchenStore store, ILogger<KitchenExpiryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try { if (!await store.ExpireOneAsync(token)) await Task.Delay(1000, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception e) { logger.LogError(e, "Kitchen expiry failed"); await Task.Delay(2000, token); }
        }
    }
}
