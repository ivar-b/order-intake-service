using OrderIntake.Domain.Capacity;
using OrderIntake.Domain.Orders;

namespace OrderIntake.Tests;

public class OrderEvaluatorTests
{
    private readonly Domain.Configuration.CapacityCatalog _catalog = TestData.SampleCatalog();

    private OrderDecision Evaluate(OrderMessage m, CommittedLoad? load = null) =>
        OrderEvaluator.Evaluate(_catalog, m.Payload, m.SentAt, load ?? CommittedLoad.Empty);

    [Theory]
    // Detroit is EDT (UTC-4) until 2026-11-01 and EST (UTC-5) after: PARCEL cutoff 11:00 local.
    [InlineData("2026-10-30", "2026-10-30T15:00:00Z")]
    [InlineData("2026-11-02", "2026-11-02T16:00:00Z")]
    public void Cutoff_is_store_local_wall_clock_and_follows_DST(string shipDate, string expectedCutoffUtc)
    {
        var deadlines = CarrierSchedule.Compute(
            _catalog.FindCarrier("PARCEL")!, DateOnly.Parse(shipDate), _catalog.GetTimeZone("101"));

        Assert.Equal(DateTimeOffset.Parse(expectedCutoffUtc), deadlines.OrderCutoffUtc);
        Assert.Equal(new TimeOnly(11, 0), TimeOnly.FromDateTime(deadlines.OrderCutoffLocal.DateTime));
        Assert.Equal(new TimeOnly(11, 30), TimeOnly.FromDateTime(deadlines.StagingDeadlineLocal.DateTime));
    }

    [Theory]
    [InlineData("2026-11-23T16:00:00Z", true)]  // exactly at cutoff: on time
    [InlineData("2026-11-23T16:00:01Z", false)] // one second after
    public void Cutoff_boundary_is_inclusive(string sentAt, bool accepted)
    {
        var decision = Evaluate(TestData.Order("m", "o", sentAt, "2026-11-23"));

        Assert.Equal(accepted, decision.Accepted);
        if (!accepted) Assert.Equal([ReasonCodes.PastCutoff], decision.ReasonCodes);
    }

    [Fact]
    public void Reports_every_failing_dimension()
    {
        // PARCEL blackout on 2026-11-26 (Thursday, 3/12), sent after cutoff, and over both limits.
        var decision = Evaluate(
            TestData.Order("m", "o", "2026-11-26T20:00:00Z", "2026-11-26", qty: 5),
            new CommittedLoad(3, 10));

        Assert.False(decision.Accepted);
        Assert.Equal(
            [ReasonCodes.CarrierUnavailable, ReasonCodes.PastCutoff, ReasonCodes.NoOrderCapacity, ReasonCodes.NoItemCapacity],
            decision.ReasonCodes);
    }

    [Fact]
    public void Carrier_not_assigned_to_store_is_unavailable()
    {
        var decision = Evaluate(TestData.Order("m", "o", "2026-11-25T12:00:00Z", "2026-11-25", storeId: "245", carrier: "LASTMILE"));

        Assert.Equal([ReasonCodes.CarrierUnavailable], decision.ReasonCodes);
    }

    [Fact]
    public void Shut_off_reports_STORE_SHUT_OFF_without_redundant_capacity_codes()
    {
        var decision = Evaluate(TestData.Order("m", "o", "2026-11-23T20:00:00Z", "2026-11-24", storeId: "245"));

        Assert.Equal([ReasonCodes.StoreShutOff], decision.ReasonCodes);
    }

    [Fact]
    public void Capacity_is_checked_against_committed_load_on_both_limits()
    {
        var fitsExactly = Evaluate(TestData.Order("m", "o", "2026-11-22T14:00:00Z", "2026-11-23", qty: 2), new CommittedLoad(2, 10));
        var tooManyItems = Evaluate(TestData.Order("m", "o", "2026-11-22T14:00:00Z", "2026-11-23", qty: 3), new CommittedLoad(2, 10));

        Assert.True(fitsExactly.Accepted);
        Assert.Equal([ReasonCodes.NoItemCapacity], tooManyItems.ReasonCodes);
    }

    [Fact]
    public void Unknown_store_and_non_positive_qty_are_invalid()
    {
        var decision = Evaluate(TestData.Order("m", "o", "2026-11-22T14:00:00Z", "2026-11-23", qty: 0, storeId: "999"));

        Assert.Equal([ReasonCodes.InvalidOrder], decision.ReasonCodes);
        Assert.Equal(2, decision.Details.Count);
    }
}
