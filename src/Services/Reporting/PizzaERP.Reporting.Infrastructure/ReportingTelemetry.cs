using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace PizzaERP.Reporting.Infrastructure;

public static class ReportingTelemetry
{
    private static readonly Meter Meter = new("PizzaERP.Reporting");
    private static readonly Counter<long> Events = Meter.CreateCounter<long>("reporting.events.processed");
    private static readonly Histogram<double> Lag = Meter.CreateHistogram<double>("reporting.event.age", "s");
    private static readonly ConcurrentDictionary<string, double> Ages = new();
    private static long building, parked;
    static ReportingTelemetry()
    {
        Meter.CreateObservableGauge("reporting.source.snapshot_age", () => FactNormalizer.Sources.Select(s => new Measurement<double>(Ages.GetValueOrDefault(s, -1), new KeyValuePair<string, object?>("source", s))), "s");
        Meter.CreateObservableGauge("reporting.generations.building", () => Interlocked.Read(ref building));
        Meter.CreateObservableGauge("reporting.quarantine.records", () => Interlocked.Read(ref parked));
    }
    internal static void Event(string source, DateTimeOffset at)
    { var tag = new KeyValuePair<string, object?>("source", source); Events.Add(1, tag); Lag.Record(Math.Max(0, (DateTimeOffset.UtcNow - at).TotalSeconds), tag); }
    internal static void Snapshot(string source, double age) => Ages[source] = age;
    internal static void Queue(long rebuilds, long quarantine) { Interlocked.Exchange(ref building, rebuilds); Interlocked.Exchange(ref parked, quarantine); }
}
public sealed partial class ReportingStore
{
    public async Task ObserveAsync(CancellationToken token)
    {
        await using var c = await messages.OpenAsync(token);
        foreach (var source in FactNormalizer.Sources)
        {
            await using var cmd = Cmd(c, null, "SELECT COALESCE(MAX(CONVERT(float,DATEDIFF_BIG(second,s.CapturedAt,SYSUTCDATETIME()))),-1) FROM Reporting.Sources s JOIN Reporting.Active a ON a.TenantId=s.TenantId AND a.GenerationId=s.GenerationId WHERE s.Source=@s", ("@s", source));
            ReportingTelemetry.Snapshot(source, Convert.ToDouble(await cmd.ExecuteScalarAsync(token)));
        }
        await using var stats = Cmd(c, null, "SELECT (SELECT COUNT_BIG(*) FROM Reporting.Generations WHERE State='Building'),(SELECT COUNT_BIG(*) FROM Messaging.Quarantine)");
        await using var r = await stats.ExecuteReaderAsync(token); await r.ReadAsync(token); ReportingTelemetry.Queue(r.GetInt64(0), r.GetInt64(1));
    }
}
public sealed class ReportingObserver(ReportingStore store, ILogger<ReportingObserver> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try { await store.ObserveAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch { logger.LogError("Reporting local health observation failed"); }
            try { await Task.Delay(TimeSpan.FromSeconds(5), token); } catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        }
    }
}
