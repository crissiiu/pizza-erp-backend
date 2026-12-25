using PizzaERP.Store.Domain;

// Nullable boundary fields distinguish omitted times/day from valid midnight/Sunday values.
public sealed record StoreHoursInput(DayOfWeek? Day, TimeOnly? Opens, TimeOnly? Closes);
public sealed record StoreDefinitionInput(string Code, string Name, string TimeZoneId,
    StoreHoursInput[]? Hours, string[]? Capabilities, string? Address = null, string? Phone = null)
{
    public StoreDefinition ToDomain()
    {
        if (Hours is null || Capabilities is null || Hours.Any(h => h?.Day is null || h.Opens is null || h.Closes is null))
            throw new ArgumentException("Hours, capabilities and explicit day/opening/closing times required.");
        return new(Code, Name, TimeZoneId, Hours.Select(h => new OpeningHours(h.Day!.Value, h.Opens!.Value, h.Closes!.Value)).ToArray(), Capabilities, Address, Phone);
    }
}
