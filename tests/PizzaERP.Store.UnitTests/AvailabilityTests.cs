using PizzaERP.Store.Domain;
using PizzaERP.Ordering.Domain;
using Xunit;

public sealed class AvailabilityTests
{
    [Fact]
    public void OvernightHoursUseBranchTimezoneAndExclusiveClosingBoundary()
    {
        var definition = new StoreDefinition("A", "Branch", "Asia/Ho_Chi_Minh", [new(DayOfWeek.Monday, new(22, 0), new(2, 0))], ["delivery"]);
        definition.Validate();
        Assert.True(definition.IsInHours(DateTimeOffset.Parse("2026-12-28T15:00:00Z")));
        Assert.True(definition.IsInHours(DateTimeOffset.Parse("2026-12-28T18:59:00Z")));
        Assert.False(definition.IsInHours(DateTimeOffset.Parse("2026-12-28T19:00:00Z")));
        Assert.False(definition.IsInHours(DateTimeOffset.Parse("2026-12-29T16:00:00Z")));
    }

    [Fact]
    public void InvalidHoursCapabilitiesAndTimezoneAreRejected()
    {
        var d = new StoreDefinition("A", "Branch", "UTC", [], ["delivery"]);
        Assert.Throws<ArgumentException>(() => (d with { Hours = [new(DayOfWeek.Monday, new(9, 0), new(9, 0))] }).Validate());
        Assert.Throws<ArgumentException>(() => (d with { TimeZoneId = "unknown/pizza" }).Validate());
        Assert.Throws<ArgumentException>(() => (d with { Capabilities = ["teleport"] }).Validate());
        Assert.Throws<ArgumentException>(() => (d with { Hours = [new(DayOfWeek.Monday, new(9, 0), new(10, 0)), new(DayOfWeek.Monday, new(11, 0), new(12, 0))] }).Validate());
    }

    [Fact]
    public void FreshnessFailsClosedAtBoundaryAndUsesSourceClock()
    {
        var now = DateTimeOffset.Parse("2026-12-28T12:00:00Z");
        var view = new StoreView(Guid.NewGuid(), Guid.NewGuid(), 1, 2, true,
            new("A", "Branch", "UTC", [new(DayOfWeek.Monday, new(0, 0), new(23, 59))], ["delivery"]));
        Assert.True(StoreAvailability.Check(view, now.AddSeconds(-59), now, TimeSpan.FromSeconds(60), "delivery").Allowed);
        Assert.Equal("store_projection_stale", StoreAvailability.Check(view, now.AddSeconds(-60), now, TimeSpan.FromSeconds(60), "delivery").Reason);
        Assert.Equal("store_projection_stale", StoreAvailability.Check(view, now.AddSeconds(6), now, TimeSpan.FromSeconds(60), "delivery").Reason);
        Assert.Equal("store_closed", StoreAvailability.Check(view with { IsOpen = false }, now, now, TimeSpan.FromSeconds(60), "delivery").Reason);
        Assert.Equal("capability_unavailable", StoreAvailability.Check(view, now, now, TimeSpan.FromSeconds(60), "carryout").Reason);
        Assert.Equal("store_projection_missing", StoreAvailability.Check(null, now, now, TimeSpan.FromSeconds(60), "delivery").Reason);
    }
}
