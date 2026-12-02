using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using OrderIntake.Domain.Orders;
using OrderIntake.Infrastructure;
using OrderIntake.Infrastructure.Intake;
using OrderIntake.Infrastructure.Json;
using OrderIntake.Infrastructure.Publishing;

namespace OrderIntake.Worker;

/// <summary>
/// Reads the OMS message file in arrival order and feeds it to <see cref="IntakeProcessor"/> concurrently.
/// <para>
/// Messages are partitioned by store (like Service Bus sessions keyed by storeId): partitions run in
/// parallel, messages within a partition run in arrival order. Correctness does not depend on this â€”
/// the processor is safe under any interleaving â€” but it makes competition for the last slot of a
/// store/date resolve in arrival order, which is fair and reproducible.
/// </para>
/// </summary>
public sealed class IntakeWorker(
    IntakeProcessor processor,
    IntakeOptions options,
    OutboxSignal outboxSignal,
    ILogger<IntakeWorker> logger) : BackgroundService
{
    private const int MaxAttempts = 5;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var messages = IntakeJson.LoadMessages(options.MessagesPath);
        logger.LogInformation("Loaded {Count} message(s) from {Path}", messages.Count, options.MessagesPath);

        var partitionCount = Math.Max(1, options.MaxConcurrency);
        var partitions = Enumerable.Range(0, partitionCount)
            .Select(_ => Channel.CreateUnbounded<(int Index, OrderMessage Message)>(new UnboundedChannelOptions { SingleReader = true }))
            .ToArray();
        var results = new ProcessingResult?[messages.Count];

        var consumers = partitions
            .Select(channel => Task.Run(() => ConsumeAsync(channel.Reader, results, stoppingToken), stoppingToken))
            .ToArray();

        for (var i = 0; i < messages.Count; i++)
        {
            var (message, raw) = messages[i];
            if (message is null)
            {
                logger.LogWarning("Dead-lettering unparseable message #{Index}: {Raw}", i + 1, raw);
                results[i] = new ProcessingResult(null, null, 0, ProcessingOutcome.DeadLettered, [], "Unparseable JSON");
                continue;
            }

            var key = message.Payload?.StoreId ?? message.OrderId ?? message.MessageId ?? "";
            var partition = (int)((uint)StringComparer.Ordinal.GetHashCode(key) % (uint)partitionCount);
            await partitions[partition].Writer.WriteAsync((i, message), stoppingToken);
        }

        foreach (var channel in partitions)
        {
            channel.Writer.Complete();
        }

        await Task.WhenAll(consumers);
        outboxSignal.Notify();

        LogSummary(messages, results);
        await WriteOutcomesAsync(results, stoppingToken);
    }

    private async Task ConsumeAsync(
        ChannelReader<(int Index, OrderMessage Message)> reader,
        ProcessingResult?[] results,
        CancellationToken ct)
    {
        await foreach (var (index, message) in reader.ReadAllAsync(ct))
        {
            results[index] = await ProcessWithRetryAsync(message, ct);
            outboxSignal.Notify();
        }
    }

    private async Task<ProcessingResult> ProcessWithRetryAsync(OrderMessage message, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await processor.ProcessAsync(message, ct);
            }
            catch (Exception ex) when (attempt < MaxAttempts && IsTransient(ex))
            {
                // Safe to retry: the transaction rolled back and processing is idempotent.
                logger.LogWarning(ex, "Transient failure on {MessageId}, attempt {Attempt}", message.MessageId, attempt);
                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Dead-lettering {MessageId} after {Attempt} attempt(s)", message.MessageId, attempt);
                return new ProcessingResult(message.MessageId, message.OrderId, message.Version,
                    ProcessingOutcome.DeadLettered, [], ex.Message);
            }
        }
    }

    private static bool IsTransient(Exception ex) =>
        ex is SqliteException { SqliteErrorCode: 5 or 6 } // SQLITE_BUSY, SQLITE_LOCKED
        || ex.InnerException is SqliteException { SqliteErrorCode: 5 or 6 };

    private void LogSummary(IReadOnlyList<(OrderMessage? Message, string Raw)> messages, ProcessingResult?[] results)
    {
        var lines = results.Select((r, i) =>
            $"  #{i + 1,-3} {r?.MessageId ?? "?",-6} {r?.OrderId ?? "?",-7} v{r?.Version} {messages[i].Message?.Type,-13} " +
            $"{r?.Outcome,-12} {string.Join(",", r?.ReasonCodes ?? [])} {r?.Note}");
        logger.LogInformation("Intake complete:{NewLine}{Lines}", Environment.NewLine, string.Join(Environment.NewLine, lines));
    }

    private async Task WriteOutcomesAsync(ProcessingResult?[] results, CancellationToken ct)
    {
        var path = Path.Combine(Path.GetDirectoryName(options.DecisionsPath)!, "outcomes.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(results, new JsonSerializerOptions(IntakeJson.Options)
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        }), ct);
        logger.LogInformation("Wrote per-message outcomes to {Path}", path);
    }
}
