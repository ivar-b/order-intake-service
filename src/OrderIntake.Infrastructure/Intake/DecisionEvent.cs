namespace OrderIntake.Infrastructure.Intake;

public static class DecisionEventTypes
{
    public const string OrderAccepted = "OrderAccepted";
    public const string OrderRejected = "OrderRejected";
}

/// <summary>
/// Event published to OMS. <see cref="OrderId"/> + <see cref="Version"/> identify the decision, so
/// OMS can de-duplicate (publication is at-least-once) and ignore decisions for superseded versions.
/// </summary>
public sealed record DecisionEvent(
    string EventType,
    string OrderId,
    int Version,
    string SourceMessageId,
    string? StoreId,
    string? Carrier,
    DateOnly? ShipDate,
    int TotalItems,
    IReadOnlyList<string> ReasonCodes,
    IReadOnlyList<string> Details,
    DateTimeOffset EvaluatedAt,
    DateTimeOffset DecidedAtUtc);
