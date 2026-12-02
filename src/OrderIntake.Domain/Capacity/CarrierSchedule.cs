using OrderIntake.Domain.Configuration;

namespace OrderIntake.Domain.Capacity;

/// <summary>Carrier deadlines for one store and ship date, in store-local time and UTC.</summary>
public sealed record CarrierDeadlines(
    string CarrierCode,
    DateOnly ShipDate,
    DateTimeOffset PickupWindowStartLocal,
    DateTimeOffset PickupWindowEndLocal,
    DateTimeOffset OrderCutoffLocal,
    DateTimeOffset StagingDeadlineLocal,
    bool IsBlackout)
{
    public DateTimeOffset OrderCutoffUtc => OrderCutoffLocal.ToUniversalTime();
    public DateTimeOffset StagingDeadlineUtc => StagingDeadlineLocal.ToUniversalTime();
}

public static class CarrierSchedule
{
    /// <summary>
    /// Cutoff = pickup start − fulfillment buffer; staging = pickup start − staging buffer.
    /// Both are wall-clock times in the store's zone on the ship date, so the UTC offset follows DST.
    /// </summary>
    public static CarrierDeadlines Compute(CarrierConfig carrier, DateOnly shipDate, TimeZoneInfo storeZone)
    {
        var pickupStart = shipDate.ToDateTime(carrier.PickupWindow.Start);
        var pickupEnd = shipDate.ToDateTime(carrier.PickupWindow.End);

        return new CarrierDeadlines(
            carrier.CarrierCode,
            shipDate,
            ToLocalOffset(pickupStart, storeZone),
            ToLocalOffset(pickupEnd, storeZone),
            ToLocalOffset(pickupStart.AddMinutes(-carrier.FulfillmentBufferMinutes), storeZone),
            ToLocalOffset(pickupStart.AddMinutes(-carrier.StagingBufferMinutes), storeZone),
            carrier.BlackoutDates.Contains(shipDate));
    }

    private static DateTimeOffset ToLocalOffset(DateTime wallClock, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        // Pickup windows are midday; a DST gap/overlap is not expected. If one did occur,
        // GetUtcOffset picks the standard offset, which is deterministic.
        return new DateTimeOffset(unspecified, zone.GetUtcOffset(unspecified));
    }
}
