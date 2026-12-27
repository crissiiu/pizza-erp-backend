namespace PizzaERP.Store.Domain;

public sealed record StoreDefinition(string Code, string Name, string TimeZoneId,
    OpeningHours[] Hours, string[] Capabilities, string? Address = null, string? Phone = null)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Code) || Code.Length > 40 || string.IsNullOrWhiteSpace(Name) || Name.Length > 200)
            throw new ArgumentException("Store code (1-40) and name (1-200) required.");
        if (Address?.Length > 255 || Phone?.Length > 20) throw new ArgumentException("Address max 255; phone max 20.");
        if (string.IsNullOrWhiteSpace(TimeZoneId)) throw new ArgumentException("Timezone required.");
        try { _ = TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
        { throw new ArgumentException("Unknown timezone.", e); }
        if (Hours is null || Hours.Length > 7 || Hours.Any(h => h is null) || Hours.Select(h => h.Day).Distinct().Count() != Hours.Length)
            throw new ArgumentException("At most one opening interval per day; omit closed days.");
        foreach (var hours in Hours) hours.Validate();
        if (Capabilities is null || Capabilities.Length == 0 || Capabilities.Distinct().Count() != Capabilities.Length
            || Capabilities.Any(c => c is not ("delivery" or "carryout" or "dinein")))
            throw new ArgumentException("Capabilities: delivery, carryout, dinein; no duplicates.");
    }

    public bool IsInHours(DateTimeOffset now) => Hours.Any(h => h.Contains(
        TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId)).DateTime));
}

public sealed record StoreSnapshot(Guid Id, Guid TenantId, int StoreNumber, long Version,
    bool IsOpen, StoreDefinition Definition)
{
    public void Validate()
    {
        if (Id == Guid.Empty || TenantId == Guid.Empty || StoreNumber < 1 || Version < 1 || Definition is null)
            throw new ArgumentException("Invalid store snapshot.");
        Definition.Validate();
    }

    public string? Rejection(DateTimeOffset now, string capability)
    {
        if (!IsOpen) return "store_closed";
        if (!Definition.Capabilities.Contains(capability)) return "capability_unavailable";
        return Definition.IsInHours(now) ? null : "outside_opening_hours";
    }
}
