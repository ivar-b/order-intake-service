namespace OrderIntake.Domain.Orders;

/// <summary>Rejection reason codes as sent to OMS.</summary>
public static class ReasonCodes
{
    public const string NoOrderCapacity = "NO_ORDER_CAPACITY";
    public const string NoItemCapacity = "NO_ITEM_CAPACITY";
    public const string CarrierUnavailable = "CARRIER_UNAVAILABLE";
    public const string PastCutoff = "PAST_CUTOFF";
    public const string StoreShutOff = "STORE_SHUT_OFF";

    /// <summary>
    /// Not in the spec: the order cannot be evaluated at all (unknown store, no items, qty &lt;= 0, ...).
    /// Rejecting (rather than silently dropping) lets OMS re-route or fix it. Open question for the PO.
    /// </summary>
    public const string InvalidOrder = "INVALID_ORDER";
}
