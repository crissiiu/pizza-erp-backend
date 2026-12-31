using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace PizzaERP.Kitchen.Infrastructure;

// Read durable counts; avoid tenant/order labels and roll back-safe in-memory counters.
public sealed class KitchenMetricsWorker(KitchenStore store, ILogger<KitchenMetricsWorker> logger) : BackgroundService
{
    private sealed record Snapshot(long Pending = 0, long Active = 0, long OldestSeconds = 0, long Rejected = 0, long Expired = 0);
    private Snapshot snapshot = new();
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        using var meter = new Meter("PizzaERP.Kitchen");
        meter.CreateObservableGauge("kitchen.slots.pending", () => Volatile.Read(ref snapshot).Pending);
        meter.CreateObservableGauge("kitchen.tickets.active", () => Volatile.Read(ref snapshot).Active);
        meter.CreateObservableGauge("kitchen.tickets.oldest", () => Volatile.Read(ref snapshot).OldestSeconds, "s");
        meter.CreateObservableGauge("kitchen.tickets.rejected", () => Volatile.Read(ref snapshot).Rejected);
        meter.CreateObservableGauge("kitchen.tickets.expired", () => Volatile.Read(ref snapshot).Expired);
        var failures = meter.CreateCounter<long>("kitchen.metrics.failures");
        while (!token.IsCancellationRequested)
        {
            try
            {
                var value = await store.MetricsAsync(token);
                Volatile.Write(ref snapshot, new(value.Pending, value.Active, value.OldestSeconds, value.Rejected, value.Expired));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception e) { failures.Add(1); logger.LogError(e, "Kitchen metrics refresh failed"); }
            await Task.Delay(TimeSpan.FromSeconds(10), token);
        }
    }
}
