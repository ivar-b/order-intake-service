namespace OrderIntake.Domain.Orders;

public static class OrderMessageTypes
{
    public const string OrderCreated = "OrderCreated";
    public const string OrderUpdated = "OrderUpdated";
}

/// <summary>
/// A message as received from OMS. Everything is nullable on purpose: the consumer must be able to
/// record and answer malformed messages rather than crash on deserialization.
/// </summary>
public sealed record OrderMessage(
    string? MessageId,
    string? Type,
    string? OrderId,
    int Version,
    DateTimeOffset SentAt,
    OrderPayload? Payload);

public sealed record OrderPayload(
    string? StoreId,
    string? Carrier,
    DateOnly? ShipDate,
    IReadOnlyList<OrderLine>? Items);

public sealed record OrderLine(string? Sku, int Qty);
