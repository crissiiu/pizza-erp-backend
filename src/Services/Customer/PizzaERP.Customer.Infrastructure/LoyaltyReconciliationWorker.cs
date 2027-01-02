using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace PizzaERP.Customer.Infrastructure;
public sealed class LoyaltyReconciliationWorker(CustomerStore store, ILogger<LoyaltyReconciliationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        long debt = 0, missing = 0;
        using var gauges = new System.Diagnostics.Metrics.Meter("PizzaERP.Customer");
        gauges.CreateObservableGauge("customer.accounts.debt", () => Interlocked.Read(ref debt));
        gauges.CreateObservableGauge("customer.orders.missing_rule", () => Interlocked.Read(ref missing));
        var nextMetrics = DateTimeOffset.MinValue;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (DateTimeOffset.UtcNow >= nextMetrics)
                {
                    var value = await store.MetricsAsync(token); Interlocked.Exchange(ref debt, value.DebtAccounts); Interlocked.Exchange(ref missing, value.MissingRules); nextMetrics = DateTimeOffset.UtcNow.AddSeconds(10);
                }
                if (!await store.ReconcileOneAsync(token)) await Task.Delay(2000, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception e) { logger.LogError(e, "Loyalty reconciliation pending; no ledger history removed"); await Task.Delay(5000, token); }
        }
    }
}
