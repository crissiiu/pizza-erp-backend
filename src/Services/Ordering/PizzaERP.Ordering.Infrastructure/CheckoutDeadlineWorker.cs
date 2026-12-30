using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PizzaERP.Ordering.Infrastructure;

public sealed class CheckoutDeadlineWorker(CheckoutStore store, ILogger<CheckoutDeadlineWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { if (!await store.ExpireOneAsync(stoppingToken)) await Task.Delay(1000, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { logger.LogError(e, "Checkout deadline processing failed"); await Task.Delay(2000, stoppingToken); }
        }
    }
}
