using OrderIntake.Domain.Configuration;

namespace OrderIntake.Domain.Capacity;

public enum CapacitySource
{
    /// <summary>No base schedule is effective on this date; capacity is zero.</summary>
    None,
    Base,
    Override,
    ShutOff,
}

public sealed record ResolvedCapacity(
    DateOnly Date,
    int MaxOrders,
    int MaxItems,
    CapacitySource Source,
    string? Reason,
    DateOnly? BaseEffectiveFrom)
{
    public bool IsShutOff => Source == CapacitySource.ShutOff;
}

/// <summary>
/// Resolves store capacity for a ship date: shut-off &gt; date override &gt; latest base schedule
/// whose <c>effectiveFrom</c> is on or before the date.
/// </summary>
public static class CapacityResolver
{
    public static ResolvedCapacity Resolve(StoreConfig store, DateOnly date)
    {
        var baseSchedule = store.BaseSchedules
            .Where(s => s.EffectiveFrom <= date)
            .MaxBy(s => s.EffectiveFrom);

        var shutOff = store.ShutOffs.FirstOrDefault(s => s.Date == date);
        if (shutOff is not null)
        {
            return new ResolvedCapacity(date, 0, 0, CapacitySource.ShutOff, shutOff.Reason, baseSchedule?.EffectiveFrom);
        }

        var dateOverride = store.Overrides.FirstOrDefault(o => o.Date == date);
        if (dateOverride is not null)
        {
            return new ResolvedCapacity(date, dateOverride.MaxOrders, dateOverride.MaxItems,
                CapacitySource.Override, dateOverride.Reason, baseSchedule?.EffectiveFrom);
        }

        if (baseSchedule is null)
        {
            return new ResolvedCapacity(date, 0, 0, CapacitySource.None, "No base schedule effective on this date", null);
        }

        // A weekday missing from the schedule means the store does not ship that day.
        var day = baseSchedule.Days.GetValueOrDefault(date.DayOfWeek, DailyCapacity.Zero);
        return new ResolvedCapacity(date, day.MaxOrders, day.MaxItems, CapacitySource.Base, null, baseSchedule.EffectiveFrom);
    }
}
