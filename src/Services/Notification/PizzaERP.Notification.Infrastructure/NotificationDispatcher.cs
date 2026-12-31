using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PizzaERP.Notification.Application;
using PizzaERP.Notification.Domain;
namespace PizzaERP.Notification.Infrastructure;
public sealed class NotificationDispatcher(NotificationStore store, INotificationProvider provider, ILogger<NotificationDispatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        var nextPurge = DateTimeOffset.MinValue;
        var nextObservation = DateTimeOffset.MinValue;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (DateTimeOffset.UtcNow >= nextPurge) { await store.PurgeRecipientSnapshotsAsync(token); nextPurge = DateTimeOffset.UtcNow.AddMinutes(10); }
                if (DateTimeOffset.UtcNow >= nextObservation) { await store.ObserveQueueAsync(token); nextObservation = DateTimeOffset.UtcNow.AddSeconds(5); }
                var work = await store.ClaimAsync(token);
                if (work is null) { await Task.Delay(250, token); continue; }
                if (!await store.StillConsentedAsync(work, token)) { await store.CancelClaimAsync(work, token); continue; }
                ProviderResult outcome; var started = System.Diagnostics.Stopwatch.GetTimestamp();
                try { outcome = await provider.SendAsync(work, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch { outcome = new(ProviderDisposition.Unknown, "provider_outcome_unknown"); }
                NotificationMetrics.Record(work, outcome, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds);
                await store.CompleteAsync(work, outcome, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch { logger.LogError("Notification dispatcher failed; durable intent and lease retained"); await Task.Delay(2000, token); }
        }
    }
}
