using OrderIntake.Domain.Orders;
using OrderIntake.Infrastructure.Intake;
using OrderIntake.Infrastructure.Json;

namespace OrderIntake.Tests;

public class IntakeProcessorTests
{
    [Fact]
    public async Task Duplicate_message_is_not_counted_twice_and_publishes_one_event()
    {
        await using var fx = await IntakeFixture.CreateAsync();
        var message = TestData.Order("m-1", "O-1", "2026-11-22T14:00:00Z", "2026-11-23", qty: 4);

        var first = await fx.Processor.ProcessAsync(message);
        var second = await fx.Processor.ProcessAsync(message);

        Assert.Equal(ProcessingOutcome.Accepted, first.Outcome);
        Assert.Equal(ProcessingOutcome.Duplicate, second.Outcome);
        Assert.Equal((1, 4), await fx.LoadAsync("101", "2026-11-23"));
        Assert.Equal(1, await fx.OutboxCountAsync());
    }

    [Fact]
    public async Task Update_arriving_before_create_wins_and_late_create_is_stale()
    {
        await using var fx = await IntakeFixture.CreateAsync();

        var update = await fx.Processor.ProcessAsync(TestData.Order("m-2", "O-1", "2026-11-22T14:12:00Z", "2026-11-23",
            qty: 5, version: 2, type: OrderMessageTypes.OrderUpdated));
        var create = await fx.Processor.ProcessAsync(TestData.Order("m-1", "O-1", "2026-11-22T14:10:00Z", "2026-11-23", qty: 2));

        Assert.Equal(ProcessingOutcome.Accepted, update.Outcome);
        Assert.Equal(ProcessingOutcome.Stale, create.Outcome);
        Assert.Equal((1, 5), await fx.LoadAsync("101", "2026-11-23"));
    }

    [Fact]
    public async Task Update_releases_previous_load_before_re_evaluating()
    {
        await using var fx = await IntakeFixture.CreateAsync();
        // 101 on Monday 2026-11-23: max 3 orders / 12 items.
        await fx.Processor.ProcessAsync(TestData.Order("m-1", "O-1", "2026-11-22T14:00:00Z", "2026-11-23", qty: 10));

        // 10 -> 12 items only fits if the order's own 10 items are released first.
        var grow = await fx.Processor.ProcessAsync(TestData.Order("m-2", "O-1", "2026-11-22T14:05:00Z", "2026-11-23",
            qty: 12, version: 2, type: OrderMessageTypes.OrderUpdated));
        Assert.Equal(ProcessingOutcome.Accepted, grow.Outcome);
        Assert.Equal((1, 12), await fx.LoadAsync("101", "2026-11-23"));

        // Moving the order to another date moves its load with it.
        var move = await fx.Processor.ProcessAsync(TestData.Order("m-3", "O-1", "2026-11-22T14:10:00Z", "2026-11-24",
            qty: 1, version: 3, type: OrderMessageTypes.OrderUpdated));
        Assert.Equal(ProcessingOutcome.Accepted, move.Outcome);
        Assert.Equal((0, 0), await fx.LoadAsync("101", "2026-11-23"));
        Assert.Equal((1, 1), await fx.LoadAsync("101", "2026-11-24"));
    }

    [Fact]
    public async Task Update_that_no_longer_fits_rejects_the_order_and_frees_its_capacity()
    {
        await using var fx = await IntakeFixture.CreateAsync();
        await fx.Processor.ProcessAsync(TestData.Order("m-1", "O-1", "2026-11-22T14:00:00Z", "2026-11-23", qty: 4));

        var result = await fx.Processor.ProcessAsync(TestData.Order("m-2", "O-1", "2026-11-22T14:05:00Z", "2026-11-23",
            qty: 13, version: 2, type: OrderMessageTypes.OrderUpdated));

        Assert.Equal(ProcessingOutcome.Rejected, result.Outcome);
        Assert.Equal([ReasonCodes.NoItemCapacity], result.ReasonCodes);
        Assert.Equal((0, 0), await fx.LoadAsync("101", "2026-11-23"));
    }

    [Fact]
    public async Task Concurrent_processing_never_oversells_and_load_matches_accepted_orders()
    {
        await using var fx = await IntakeFixture.CreateAsync();
        // 40 distinct orders for the same store/date (max 3 orders / 12 items), each delivered twice,
        // all processed at once.
        var messages = Enumerable.Range(1, 40)
            .Select(i => TestData.Order($"m-{i}", $"O-{i}", "2026-11-22T14:00:00Z", "2026-11-23", qty: 2))
            .SelectMany(m => new[] { m, m })
            .ToArray();

        var results = await Task.WhenAll(messages.Select(m => Task.Run(() => fx.Processor.ProcessAsync(m))));

        Assert.Equal(3, results.Count(r => r.Outcome == ProcessingOutcome.Accepted));
        Assert.Equal(37, results.Count(r => r.Outcome == ProcessingOutcome.Rejected));
        Assert.Equal(40, results.Count(r => r.Outcome == ProcessingOutcome.Duplicate));
        Assert.Equal((3, 6), await fx.LoadAsync("101", "2026-11-23"));
        Assert.Equal(40, await fx.OutboxCountAsync());
    }

    [Fact]
    public async Task Sample_messages_in_arrival_order_produce_the_documented_outcomes()
    {
        await using var fx = await IntakeFixture.CreateAsync();
        var messages = IntakeJson.LoadMessages(TestData.DataPath("order-messages.json"));

        var actual = new List<string>();
        foreach (var (message, _) in messages)
        {
            var r = await fx.Processor.ProcessAsync(message!);
            actual.Add($"{r.MessageId} {r.OrderId} {r.Outcome} {string.Join(",", r.ReasonCodes)}".TrimEnd());
        }

        string[] expected =
        [
            "m-001 O-1001 Accepted",
            "m-001 O-1001 Duplicate",
            "m-003 O-1003 Accepted",
            "m-004 O-1003 Stale",
            "m-005 O-1004 Accepted",
            "m-006 O-1005 Rejected NO_ORDER_CAPACITY",
            "m-007 O-1006 Rejected PAST_CUTOFF",
            "m-008 O-2001 Rejected STORE_SHUT_OFF",
            "m-009 O-2002 Accepted",
            "m-010 O-1007 Rejected CARRIER_UNAVAILABLE",
            "m-011 O-0901 Rejected PAST_CUTOFF",
            "m-012 O-0902 Accepted",
            "m-013 O-2003 Rejected NO_ITEM_CAPACITY",
            "m-014 O-1008 Accepted",
            "m-015 O-9999 Rejected INVALID_ORDER",
            "m-016 O-1009 Rejected NO_ORDER_CAPACITY,NO_ITEM_CAPACITY",
        ];
        Assert.Equal(expected, actual);
        Assert.Equal((3, 10), await fx.LoadAsync("101", "2026-11-23"));
    }
}
