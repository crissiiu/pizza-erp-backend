using System.Diagnostics.Metrics;
namespace PizzaERP.Customer.Infrastructure;
public static class CustomerTelemetry
{
    public static readonly Meter Meter = new("PizzaERP.Customer");
    public static readonly Counter<long> BusinessDuplicates = Meter.CreateCounter<long>("customer.business.duplicates");
    public static readonly Counter<long> Adjustments = Meter.CreateCounter<long>("customer.adjustments.attempted");
    public static readonly Histogram<double> ProjectionLag = Meter.CreateHistogram<double>("customer.projection.lag", "s");
}
