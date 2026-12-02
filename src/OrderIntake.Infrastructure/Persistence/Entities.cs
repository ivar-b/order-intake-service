namespace OrderIntake.Infrastructure.Persistence;

public enum OrderStatus
{
    Accepted,
    Rejected,
}

/// <summary>Latest known state of an order and the decision made for it.</summary>
public sealed class OrderRecord
{
    public required string OrderId { get; set; }
    public int Version { get; set; }
    public string? StoreId { get; set; }
    public string? Carrier { get; set; }
    public DateOnly? ShipDate { get; set; }
    public required string ItemsJson { get; set; }
    public int TotalItems { get; set; }
    public OrderStatus Status { get; set; }

    /// <summary>Comma-separated reason codes; empty when accepted.</summary>
    public string ReasonCodes { get; set; } = "";
    public string DetailsJson { get; set; } = "[]";
    public required string LastMessageId { get; set; }
    public DateTimeOffset SentAt { get; set; }
    public DateTimeOffset DecidedAtUtc { get; set; }
}

/// <summary>Idempotency ledger: one row per message id ever processed.</summary>
public sealed class ProcessedMessage
{
    public required string MessageId { get; set; }
    public string? OrderId { get; set; }
    public int Version { get; set; }
    public required string Outcome { get; set; }
    public DateTimeOffset ProcessedAtUtc { get; set; }
}

/// <summary>Materialized committed load per store and ship date (sum of accepted orders).</summary>
public sealed class CommittedLoadRecord
{
    public required string StoreId { get; set; }
    public DateOnly ShipDate { get; set; }
    public int Orders { get; set; }
    public int Items { get; set; }
}

/// <summary>Transactional outbox: decision events written with the decision, published afterwards.</summary>
public sealed class OutboxMessage
{
    public long Id { get; set; }
    public required string EventType { get; set; }
    public required string OrderId { get; set; }
    public required string MessageId { get; set; }
    public required string PayloadJson { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? PublishedAtUtc { get; set; }
}
