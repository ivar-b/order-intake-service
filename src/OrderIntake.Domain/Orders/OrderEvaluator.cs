using OrderIntake.Domain.Capacity;
using OrderIntake.Domain.Configuration;

namespace OrderIntake.Domain.Orders;

/// <summary>Orders and items already accepted for a store and ship date.</summary>
public readonly record struct CommittedLoad(int Orders, int Items)
{
    public static readonly CommittedLoad Empty = new(0, 0);
}

public sealed record OrderDecision(
    bool Accepted,
    IReadOnlyList<string> ReasonCodes,
    IReadOnlyList<string> Details,
    int TotalItems)
{
    public static OrderDecision Accept(int totalItems) => new(true, [], [], totalItems);
}

/// <summary>
/// Pure accept/reject rules. It evaluates every dimension and reports every failing one.
/// The caller supplies the committed load <b>excluding</b> this order's own previous acceptance,
/// and is responsible for making read-evaluate-commit atomic.
/// </summary>
public static class OrderEvaluator
{
    public static OrderDecision Evaluate(
        CapacityCatalog catalog,
        OrderPayload? payload,
        DateTimeOffset now,
        CommittedLoad committed)
    {
        var invalid = Validate(catalog, payload);
        if (invalid.Count > 0)
        {
            var qty = payload?.Items?.Sum(i => Math.Max(i.Qty, 0)) ?? 0;
            return new OrderDecision(false, [ReasonCodes.InvalidOrder], invalid, qty);
        }

        // Validate guarantees these are present.
        var store = catalog.FindStore(payload!.StoreId!)!;
        var shipDate = payload.ShipDate!.Value;
        var carrierCode = payload.Carrier!;
        var totalItems = payload.Items!.Sum(i => i.Qty);

        var codes = new List<string>();
        var details = new List<string>();

        // Carrier dimension: known, assigned to the store, not blacked out.
        var carrier = catalog.FindCarrier(carrierCode);
        if (carrier is null)
        {
            codes.Add(ReasonCodes.CarrierUnavailable);
            details.Add($"Carrier '{carrierCode}' is not configured.");
        }
        else
        {
            if (!store.Carriers.Contains(carrierCode))
            {
                codes.Add(ReasonCodes.CarrierUnavailable);
                details.Add($"Carrier '{carrierCode}' is not assigned to store {store.StoreId}.");
            }

            var deadlines = CarrierSchedule.Compute(carrier, shipDate, catalog.GetTimeZone(store.StoreId));
            if (deadlines.IsBlackout)
            {
                if (!codes.Contains(ReasonCodes.CarrierUnavailable))
                    codes.Add(ReasonCodes.CarrierUnavailable);
                details.Add($"Carrier '{carrierCode}' has a blackout on {shipDate:yyyy-MM-dd}.");
            }

            // Cutoff dimension. Strictly "after" the cutoff fails; exactly at the cutoff is on time.
            if (now > deadlines.OrderCutoffUtc)
            {
                codes.Add(ReasonCodes.PastCutoff);
                details.Add($"Sent {now.UtcDateTime:O} after cutoff {deadlines.OrderCutoffLocal:O} ({deadlines.OrderCutoffUtc.UtcDateTime:O}).");
            }
        }

        // Capacity dimension.
        var capacity = CapacityResolver.Resolve(store, shipDate);
        if (capacity.IsShutOff)
        {
            // Zero capacity is a consequence of the shut-off, so capacity codes are not repeated.
            codes.Add(ReasonCodes.StoreShutOff);
            details.Add($"Store {store.StoreId} is shut off on {shipDate:yyyy-MM-dd}: {capacity.Reason}.");
        }
        else
        {
            if (committed.Orders + 1 > capacity.MaxOrders)
            {
                codes.Add(ReasonCodes.NoOrderCapacity);
                details.Add($"Orders: {committed.Orders} committed + 1 > max {capacity.MaxOrders} ({capacity.Source}).");
            }

            if (committed.Items + totalItems > capacity.MaxItems)
            {
                codes.Add(ReasonCodes.NoItemCapacity);
                details.Add($"Items: {committed.Items} committed + {totalItems} > max {capacity.MaxItems} ({capacity.Source}).");
            }
        }

        return codes.Count == 0
            ? OrderDecision.Accept(totalItems)
            : new OrderDecision(false, codes, details, totalItems);
    }

    private static List<string> Validate(CapacityCatalog catalog, OrderPayload? payload)
    {
        var errors = new List<string>();
        if (payload is null)
        {
            errors.Add("Payload is missing.");
            return errors;
        }

        if (string.IsNullOrWhiteSpace(payload.StoreId))
            errors.Add("storeId is missing.");
        else if (catalog.FindStore(payload.StoreId) is null)
            errors.Add($"Store '{payload.StoreId}' is not known to this service.");

        if (string.IsNullOrWhiteSpace(payload.Carrier))
            errors.Add("carrier is missing.");

        if (payload.ShipDate is null)
            errors.Add("shipDate is missing.");

        if (payload.Items is null || payload.Items.Count == 0)
        {
            errors.Add("Order has no items.");
        }
        else
        {
            foreach (var line in payload.Items)
            {
                if (string.IsNullOrWhiteSpace(line.Sku))
                    errors.Add("An item has no sku.");
                if (line.Qty <= 0)
                    errors.Add($"Item '{line.Sku}' has non-positive qty {line.Qty}.");
            }
        }

        return errors;
    }
}
