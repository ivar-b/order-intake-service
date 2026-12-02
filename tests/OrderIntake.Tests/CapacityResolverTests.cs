using OrderIntake.Domain.Capacity;

namespace OrderIntake.Tests;

public class CapacityResolverTests
{
    private readonly Domain.Configuration.CapacityCatalog _catalog = TestData.SampleCatalog();

    [Fact]
    public void Shut_off_takes_precedence_over_override_on_the_same_date()
    {
        var result = CapacityResolver.Resolve(_catalog.FindStore("245")!, new DateOnly(2026, 11, 24));

        Assert.Equal(CapacitySource.ShutOff, result.Source);
        Assert.Equal((0, 0), (result.MaxOrders, result.MaxItems));
        Assert.Equal("Ice storm", result.Reason);
    }

    [Fact]
    public void Override_replaces_base_values()
    {
        var result = CapacityResolver.Resolve(_catalog.FindStore("101")!, new DateOnly(2026, 11, 27));

        Assert.Equal(CapacitySource.Override, result.Source);
        Assert.Equal((5, 20), (result.MaxOrders, result.MaxItems));
    }

    [Theory]
    [InlineData("2026-11-27", 10, 40, "2026-01-05")] // Friday, before the new schedule
    [InlineData("2026-11-29", 0, 0, "2026-01-05")]   // Sunday the day before
    [InlineData("2026-11-30", 4, 10, "2026-11-30")]  // effectiveFrom is inclusive
    [InlineData("2026-12-05", 4, 10, "2026-11-30")]
    public void Latest_base_schedule_on_or_before_the_date_wins(string date, int orders, int items, string effectiveFrom)
    {
        var result = CapacityResolver.Resolve(_catalog.FindStore("245")!, DateOnly.Parse(date));

        Assert.Equal(CapacitySource.Base, result.Source);
        Assert.Equal((orders, items), (result.MaxOrders, result.MaxItems));
        Assert.Equal(DateOnly.Parse(effectiveFrom), result.BaseEffectiveFrom);
    }

    [Fact]
    public void Date_before_any_schedule_has_zero_capacity()
    {
        var result = CapacityResolver.Resolve(_catalog.FindStore("101")!, new DateOnly(2025, 12, 31));

        Assert.Equal(CapacitySource.None, result.Source);
        Assert.Equal((0, 0), (result.MaxOrders, result.MaxItems));
    }
}
