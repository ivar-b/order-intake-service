using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OrderIntake.Domain.Configuration;
using OrderIntake.Domain.Orders;
using OrderIntake.Infrastructure.Json;
using OrderIntake.Infrastructure.Persistence;

namespace OrderIntake.Infrastructure.Intake;

public enum ProcessingOutcome
{
    Accepted,
    Rejected,

    /// <summary>Message id already processed (at-least-once redelivery). No state change, no event.</summary>
    Duplicate,

    /// <summary>A same-or-newer version of the order was already processed. No state change, no event.</summary>
    Stale,

    /// <summary>Envelope cannot be processed (no id, unknown type, ...). Parked for investigation.</summary>
    DeadLettered,
}

public sealed record ProcessingResult(
    string? MessageId,
    string? OrderId,
    int Version,
    ProcessingOutcome Outcome,
    IReadOnlyList<string> ReasonCodes,
    string? Note = null);

/// <summary>
/// Makes and persists the authoritative decision for one message.
/// <para>
/// The whole read-evaluate-commit runs in one SQLite <c>BEGIN IMMEDIATE</c> transaction, which takes the
/// database write lock up front. Concurrent callers (threads or processes) therefore serialize on the
/// capacity check, so the committed load can never be oversold, and the idempotency check, order
/// upsert, load update and outbox insert are all-or-nothing.
/// </para>
/// </summary>
public sealed class IntakeProcessor(
    IDbContextFactory<IntakeDbContext> dbFactory,
    CapacityCatalog catalog,
    TimeProvider timeProvider,
    ILogger<IntakeProcessor> logger)
{
    /// <summary>Trace source for one span per message (shown in the Aspire dashboard).</summary>
    public const string ActivitySourceName = "OrderIntake.Intake";

    private static readonly System.Diagnostics.ActivitySource ActivitySource = new(ActivitySourceName);

    public async Task<ProcessingResult> ProcessAsync(OrderMessage message, CancellationToken ct = default)
    {
        using var activity = ActivitySource.StartActivity("ProcessOrderMessage");
        activity?.SetTag("intake.message_id", message.MessageId);
        activity?.SetTag("intake.order_id", message.OrderId);
        activity?.SetTag("intake.version", message.Version);
        activity?.SetTag("intake.store_id", message.Payload?.StoreId);

        var result = await ProcessCoreAsync(message, ct);

        activity?.SetTag("intake.outcome", result.Outcome.ToString());
        activity?.SetTag("intake.reason_codes", string.Join(',', result.ReasonCodes));
        logger.LogInformation("{MessageId} {OrderId} v{Version}: {Outcome} {ReasonCodes}",
            result.MessageId, result.OrderId, result.Version, result.Outcome, string.Join(',', result.ReasonCodes));
        return result;
    }

    private async Task<ProcessingResult> ProcessCoreAsync(OrderMessage message, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(message.MessageId) || string.IsNullOrWhiteSpace(message.OrderId))
        {
            // Without ids we can neither de-duplicate nor tell OMS which order this was.
            logger.LogWarning("Dead-lettering message without messageId/orderId: {@Message}", message);
            return new ProcessingResult(message.MessageId, message.OrderId, message.Version,
                ProcessingOutcome.DeadLettered, [], "messageId or orderId missing");
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct); // BEGIN IMMEDIATE

        if (await db.ProcessedMessages.AnyAsync(m => m.MessageId == message.MessageId, ct))
        {
            return new ProcessingResult(message.MessageId, message.OrderId, message.Version, ProcessingOutcome.Duplicate, []);
        }

        var now = timeProvider.GetUtcNow();

        if (message.Type is not (OrderMessageTypes.OrderCreated or OrderMessageTypes.OrderUpdated))
        {
            return await Finish(db, tx, message, now,
                new ProcessingResult(message.MessageId, message.OrderId, message.Version, ProcessingOutcome.DeadLettered, [],
                    $"Unknown message type '{message.Type}'"), ct);
        }

        var existing = await db.Orders.SingleOrDefaultAsync(o => o.OrderId == message.OrderId, ct);

        // Versions, not arrival order, decide which state wins. OrderCreated vs OrderUpdated is informational:
        // an update for an unseen order is evaluated as-is (it is the latest state OMS has), and a create
        // that arrives after a newer update is stale.
        if (existing is not null && existing.Version >= message.Version)
        {
            return await Finish(db, tx, message, now,
                new ProcessingResult(message.MessageId, message.OrderId, message.Version, ProcessingOutcome.Stale, [],
                    $"Order already at version {existing.Version}"), ct);
        }

        // Release this order's previous acceptance so it does not compete with itself.
        if (existing is { Status: OrderStatus.Accepted, StoreId: not null, ShipDate: not null })
        {
            var previous = await GetLoadAsync(db, existing.StoreId, existing.ShipDate.Value, ct);
            previous.Orders -= 1;
            previous.Items -= existing.TotalItems;
        }

        var payload = message.Payload;
        CommittedLoadRecord? load = null;
        var committed = CommittedLoad.Empty;
        if (payload is { StoreId: not null, ShipDate: not null } && catalog.FindStore(payload.StoreId) is not null)
        {
            load = await GetLoadAsync(db, payload.StoreId, payload.ShipDate.Value, ct);
            committed = new CommittedLoad(load.Orders, load.Items);
        }

        var decision = OrderEvaluator.Evaluate(catalog, payload, message.SentAt, committed);

        if (decision.Accepted)
        {
            load!.Orders += 1;
            load.Items += decision.TotalItems;
        }

        var record = existing ?? new OrderRecord
        {
            OrderId = message.OrderId,
            ItemsJson = "[]",
            LastMessageId = message.MessageId,
        };
        record.Version = message.Version;
        record.StoreId = payload?.StoreId;
        record.Carrier = payload?.Carrier;
        record.ShipDate = payload?.ShipDate;
        record.ItemsJson = JsonSerializer.Serialize(payload?.Items ?? [], IntakeJson.Options);
        record.TotalItems = decision.TotalItems;
        record.Status = decision.Accepted ? OrderStatus.Accepted : OrderStatus.Rejected;
        record.ReasonCodes = string.Join(',', decision.ReasonCodes);
        record.DetailsJson = JsonSerializer.Serialize(decision.Details, IntakeJson.Options);
        record.LastMessageId = message.MessageId;
        record.SentAt = message.SentAt;
        record.DecidedAtUtc = now;
        if (existing is null)
        {
            db.Orders.Add(record);
        }

        var evt = new DecisionEvent(
            decision.Accepted ? DecisionEventTypes.OrderAccepted : DecisionEventTypes.OrderRejected,
            message.OrderId, message.Version, message.MessageId,
            payload?.StoreId, payload?.Carrier, payload?.ShipDate, decision.TotalItems,
            decision.ReasonCodes, decision.Details, message.SentAt, now);

        db.Outbox.Add(new OutboxMessage
        {
            EventType = evt.EventType,
            OrderId = evt.OrderId,
            MessageId = message.MessageId,
            PayloadJson = JsonSerializer.Serialize(evt, IntakeJson.Options),
            CreatedAtUtc = now,
        });

        return await Finish(db, tx, message, now,
            new ProcessingResult(message.MessageId, message.OrderId, message.Version,
                decision.Accepted ? ProcessingOutcome.Accepted : ProcessingOutcome.Rejected, decision.ReasonCodes), ct);
    }

    private static async Task<ProcessingResult> Finish(
        IntakeDbContext db,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx,
        OrderMessage message,
        DateTimeOffset now,
        ProcessingResult result,
        CancellationToken ct)
    {
        db.ProcessedMessages.Add(new ProcessedMessage
        {
            MessageId = message.MessageId!,
            OrderId = message.OrderId,
            Version = message.Version,
            Outcome = result.Outcome.ToString(),
            ProcessedAtUtc = now,
        });

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }

    private static async Task<CommittedLoadRecord> GetLoadAsync(IntakeDbContext db, string storeId, DateOnly shipDate, CancellationToken ct)
    {
        var load = db.CommittedLoads.Local.FirstOrDefault(l => l.StoreId == storeId && l.ShipDate == shipDate)
                   ?? await db.CommittedLoads.SingleOrDefaultAsync(l => l.StoreId == storeId && l.ShipDate == shipDate, ct);
        if (load is null)
        {
            load = new CommittedLoadRecord { StoreId = storeId, ShipDate = shipDate };
            db.CommittedLoads.Add(load);
        }

        return load;
    }
}
