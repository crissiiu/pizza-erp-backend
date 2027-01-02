using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace PizzaERP.Promotion.Infrastructure;
public sealed class PromotionExpiryWorker(PromotionStore store, ILogger<PromotionExpiryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        using var meter = new System.Diagnostics.Metrics.Meter("PizzaERP.Promotion");
        long held = 0, confirmed = 0, expired = 0, overdue = 0;
        meter.CreateObservableGauge("promotion.reservations.held", () => Interlocked.Read(ref held));
        meter.CreateObservableGauge("promotion.redemptions.confirmed", () => Interlocked.Read(ref confirmed));
        meter.CreateObservableGauge("promotion.reservations.expired", () => Interlocked.Read(ref expired));
        meter.CreateObservableGauge("promotion.reservations.overdue", () => Interlocked.Read(ref overdue), "s");
        var nextMetrics = DateTimeOffset.MinValue;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (DateTimeOffset.UtcNow >= nextMetrics)
                {
                    var value = await store.MetricsAsync(token); Interlocked.Exchange(ref held, value.Held); Interlocked.Exchange(ref confirmed, value.Confirmed); Interlocked.Exchange(ref expired, value.Expired); Interlocked.Exchange(ref overdue, value.OverdueSeconds); nextMetrics = DateTimeOffset.UtcNow.AddSeconds(10);
                }
                if (!await store.ExpireOneAsync(token)) await Task.Delay(1000, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception e) { logger.LogError(e, "Promotion expiry remains pending"); await Task.Delay(2000, token); }
        }
    }
}
