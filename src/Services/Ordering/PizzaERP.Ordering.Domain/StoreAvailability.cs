namespace PizzaERP.Ordering.Domain;

// Consumer-owned contract; Ordering never references the Store implementation.
public sealed record StoreHours(DayOfWeek Day, TimeOnly Opens, TimeOnly Closes)
{
    public bool Contains(DateTime local)
    {
        var time = TimeOnly.FromDateTime(local);
        return Opens < Closes ? local.DayOfWeek == Day && time >= Opens && time < Closes
            : (local.DayOfWeek == Day && time >= Opens) || (local.DayOfWeek == (DayOfWeek)(((int)Day + 1) % 7) && time < Closes);
    }
}
public sealed record StoreDetails(string Code, string Name, string TimeZoneId, StoreHours[] Hours, string[] Capabilities,
    string? Address = null, string? Phone = null);
public sealed record StoreView(Guid Id, Guid TenantId, int StoreNumber, long Version, bool IsOpen, StoreDetails Definition)
{
    public void Validate()
    {
        if (Id == Guid.Empty || TenantId == Guid.Empty || StoreNumber < 1 || Version < 1 || Definition is null
            || string.IsNullOrWhiteSpace(Definition.Code) || Definition.Code.Length > 40
            || string.IsNullOrWhiteSpace(Definition.Name) || Definition.Name.Length > 200
            || Definition.Address?.Length > 255 || Definition.Phone?.Length > 20
            || string.IsNullOrWhiteSpace(Definition.TimeZoneId) || Definition.Hours is null || Definition.Hours.Length > 7
            || Definition.Hours.Any(h => h is null || !Enum.IsDefined(h.Day) || h.Opens == h.Closes)
            || Definition.Hours.Select(h => h.Day).Distinct().Count() != Definition.Hours.Length
            || Definition.Capabilities is null || Definition.Capabilities.Length == 0
            || Definition.Capabilities.Distinct().Count() != Definition.Capabilities.Length
            || Definition.Capabilities.Any(c => c is not ("delivery" or "carryout" or "dinein")))
            throw new ArgumentException("Invalid Store projection payload.");
        _ = TimeZoneInfo.FindSystemTimeZoneById(Definition.TimeZoneId);
    }
}

public sealed record StoreAdmission(bool Allowed, string? Reason, long? StoreVersion);
public static class StoreAvailability
{
    public static StoreAdmission Check(StoreView? store, DateTimeOffset verifiedAt, DateTimeOffset now, TimeSpan maxAge, string capability)
    {
        if (maxAge <= TimeSpan.Zero || maxAge > TimeSpan.FromSeconds(60)) throw new ArgumentOutOfRangeException(nameof(maxAge));
        if (store is null) return new(false, "store_projection_missing", null);
        if (!store.IsOpen) return new(false, "store_closed", store.Version);
        if (verifiedAt > now.AddSeconds(5) || now - verifiedAt >= maxAge) return new(false, "store_projection_stale", store.Version);
        if (!store.Definition.Capabilities.Contains(capability)) return new(false, "capability_unavailable", store.Version);
        var local = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(store.Definition.TimeZoneId)).DateTime;
        return store.Definition.Hours.Any(h => h.Contains(local)) ? new(true, null, store.Version) : new(false, "outside_opening_hours", store.Version);
    }
}
