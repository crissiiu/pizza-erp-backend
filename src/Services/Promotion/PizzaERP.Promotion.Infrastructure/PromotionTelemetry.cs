using System.Diagnostics.Metrics;
namespace PizzaERP.Promotion.Infrastructure;
public static class PromotionTelemetry
{
    public static readonly Meter Meter = new("PizzaERP.Promotion");
    public static readonly Histogram<double> GateWait = Meter.CreateHistogram<double>("promotion.quota.lock_wait", "ms");
    public static readonly Counter<long> Duplicates = Meter.CreateCounter<long>("promotion.commands.duplicates");
}
