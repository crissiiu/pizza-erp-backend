using System.Diagnostics.Metrics;
using PizzaERP.Notification.Application;
namespace PizzaERP.Notification.Infrastructure;

public static class NotificationMetrics
{
    private static readonly Meter Meter = new("PizzaERP.Notification");
    private static readonly Counter<long> Attempts = Meter.CreateCounter<long>("notification.provider.attempts");
    private static readonly Histogram<double> Latency = Meter.CreateHistogram<double>("notification.provider.duration", "s");
    private static long pending, dead, manual;
    private static double age;
    static NotificationMetrics()
    {
        Meter.CreateObservableGauge("notification.backlog", () => Interlocked.Read(ref pending));
        Meter.CreateObservableGauge("notification.deadletter", () => Interlocked.Read(ref dead));
        Meter.CreateObservableGauge("notification.manual_review", () => Interlocked.Read(ref manual));
        Meter.CreateObservableGauge("notification.backlog.age", () => Volatile.Read(ref age), "s");
    }
    public static void Record(DeliveryWork work, ProviderResult result, double seconds)
    {
        var tags = new KeyValuePair<string, object?>[] { new("channel", work.Channel), new("outcome", result.Disposition.ToString()) };
        Attempts.Add(1, tags); Latency.Record(seconds, tags);
    }
    internal static void Queue(long backlog, long deadletters, long manualReview, double oldestSeconds)
    { Interlocked.Exchange(ref pending, backlog); Interlocked.Exchange(ref dead, deadletters); Interlocked.Exchange(ref manual, manualReview); Volatile.Write(ref age, oldestSeconds); }
}

public sealed partial class NotificationStore
{
    public async Task ObserveQueueAsync(CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token);
        await using var cmd = Cmd(c, null, """
            SELECT COALESCE(SUM(CASE WHEN State IN('Pending','RetryPending','Sending') THEN CONVERT(bigint,1) ELSE 0 END),0),
              COALESCE(SUM(CASE WHEN State='DeadLetter' THEN CONVERT(bigint,1) ELSE 0 END),0),
              COALESCE(SUM(CASE WHEN State='ManualReview' THEN CONVERT(bigint,1) ELSE 0 END),0),
              COALESCE(MAX(CASE WHEN State IN('Pending','RetryPending','Sending') THEN DATEDIFF_BIG(second,CreatedAt,SYSUTCDATETIME()) ELSE 0 END),0)
            FROM Notification.Intents
            """);
        await using var r = await cmd.ExecuteReaderAsync(token); await r.ReadAsync(token);
        NotificationMetrics.Queue(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), Math.Max(0, r.GetInt64(3)));
    }
}
