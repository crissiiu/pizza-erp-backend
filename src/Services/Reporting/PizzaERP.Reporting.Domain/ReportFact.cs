namespace PizzaERP.Reporting.Domain;

public sealed record ReportFact(string Key, string Metric, string Unit, decimal Value, Guid? StoreId,
    Guid ReferenceId, string Dimension, DateTimeOffset OccurredAt);

public static class ReportCalendar
{
    public static TimeZoneInfo Zone(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100) throw new ArgumentException("Time zone required");
        try { return TimeZoneInfo.FindSystemTimeZoneById(name); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { throw new ArgumentException("Unknown time zone"); }
    }
    public static (DateTimeOffset From, DateTimeOffset Until) Window(DateOnly from, DateOnly to, TimeZoneInfo zone)
    {
        if (to < from || to.DayNumber - from.DayNumber > 30) throw new ArgumentException("Report window is at most 31 days");
        return (new(TimeZoneInfo.ConvertTimeToUtc(from.ToDateTime(TimeOnly.MinValue), zone)),
            new(TimeZoneInfo.ConvertTimeToUtc(to.AddDays(1).ToDateTime(TimeOnly.MinValue), zone)));
    }
}
