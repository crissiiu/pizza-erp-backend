using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PizzaERP.Store.Infrastructure;

public sealed class StoreVerificationWorker(StoreRepository repository, ILogger<StoreVerificationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await repository.VerifyDueAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception e) { logger.LogError(e, "Store verification failed; projections will expire"); }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }
}
