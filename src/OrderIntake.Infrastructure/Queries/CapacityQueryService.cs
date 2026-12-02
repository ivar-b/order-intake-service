using Microsoft.EntityFrameworkCore;
using OrderIntake.Domain.Capacity;
using OrderIntake.Domain.Configuration;
using OrderIntake.Infrastructure.Persistence;

namespace OrderIntake.Infrastructure.Queries;

public sealed record StoreCapacityView(
    string StoreId,
    DateOnly Date,
    string TimeZone,
    CapacityView Capacity,
    LoadView Committed,
    LoadView Remaining,
    IReadOnlyList<CarrierView> Carriers);

/// <param name="Source">"base", "override", "shutOff", or "none" (no base schedule effective yet).</param>
public sealed record CapacityView(
    int MaxOrders,
    int MaxItems,
    string Source,
    string? Reason,
    DateOnly? BaseEffectiveFrom);

public sealed record LoadView(int Orders, int Items);

/// <param name="Available">Assigned to the store and not blacked out on the date.</param>
public sealed record CarrierView(
    string CarrierCode,
    bool Available,
    bool Blackout,
    LocalAndUtc PickupWindowStart,
    LocalAndUtc PickupWindowEnd,
    LocalAndUtc OrderCutoff,
    LocalAndUtc StagingDeadline);

/// <summary>
/// The same instant as store-local time with its UTC offset (<c>2026-11-23T11:00:00-05:00</c>) and as UTC
/// (<c>2026-11-23T16:00:00Z</c>).
/// </summary>
public sealed record LocalAndUtc(DateTimeOffset Local, DateTime Utc)
{
    public static LocalAndUtc From(DateTimeOffset local) => new(local, local.UtcDateTime);
}

/// <summary>Builds the read model for <c>GET /stores/{storeId}/capacity/{date}</c>.</summary>
public sealed class CapacityQueryService(CapacityCatalog catalog, IDbContextFactory<IntakeDbContext> dbFactory)
{
    /// <returns><c>null</c> when the store is unknown.</returns>
    public async Task<StoreCapacityView?> GetAsync(string storeId, DateOnly date, CancellationToken ct = default)
    {
        var store = catalog.FindStore(storeId);
        if (store is null)
        {
            return null;
        }

        var capacity = CapacityResolver.Resolve(store, date);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var load = await db.CommittedLoads.AsNoTracking()
            .SingleOrDefaultAsync(l => l.StoreId == storeId && l.ShipDate == date, ct);
        var committed = new LoadView(load?.Orders ?? 0, load?.Items ?? 0);

        // Clamp at zero: committed can exceed capacity if config is lowered after orders were accepted
        // (e.g. a shut-off added later). Accepted orders are not revoked automatically.
        var remaining = new LoadView(
            Math.Max(0, capacity.MaxOrders - committed.Orders),
            Math.Max(0, capacity.MaxItems - committed.Items));

        var zone = catalog.GetTimeZone(storeId);
        var carriers = store.Carriers
            .Select(code => catalog.FindCarrier(code))
            .OfType<CarrierConfig>()
            .Select(carrier =>
            {
                var d = CarrierSchedule.Compute(carrier, date, zone);
                return new CarrierView(
                    carrier.CarrierCode,
                    Available: !d.IsBlackout,
                    Blackout: d.IsBlackout,
                    LocalAndUtc.From(d.PickupWindowStartLocal),
                    LocalAndUtc.From(d.PickupWindowEndLocal),
                    LocalAndUtc.From(d.OrderCutoffLocal),
                    LocalAndUtc.From(d.StagingDeadlineLocal));
            })
            .ToList();

        return new StoreCapacityView(
            store.StoreId,
            date,
            store.TimeZone,
            new CapacityView(capacity.MaxOrders, capacity.MaxItems, ToSource(capacity.Source), capacity.Reason, capacity.BaseEffectiveFrom),
            committed,
            remaining,
            carriers);
    }

    private static string ToSource(CapacitySource source) => source switch
    {
        CapacitySource.Base => "base",
        CapacitySource.Override => "override",
        CapacitySource.ShutOff => "shutOff",
        _ => "none",
    };
}
