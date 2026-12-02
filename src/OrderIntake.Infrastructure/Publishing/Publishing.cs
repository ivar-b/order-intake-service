using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrderIntake.Infrastructure.Persistence;

namespace OrderIntake.Infrastructure.Publishing;

/// <summary>Output channel for decision events (file today; Service Bus topic in Azure).</summary>
public interface IDecisionPublisher
{
    Task PublishAsync(OutboxMessage message, CancellationToken ct);
}

/// <summary>Appends one JSON event per line to a file.</summary>
public sealed class JsonLinesFilePublisher : IDecisionPublisher
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonLinesFilePublisher(string path)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
    }

    public async Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await File.AppendAllTextAsync(_path, message.PayloadJson + Environment.NewLine, Encoding.UTF8, ct);
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>Lets the intake loop wake the dispatcher immediately instead of waiting for the next poll.</summary>
public sealed class OutboxSignal
{
    private readonly SemaphoreSlim _signal = new(0, int.MaxValue);

    public void Notify() => _signal.Release();

    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
}

/// <summary>
/// Publishes outbox rows in commit order and marks them published. If the process dies between publish
/// and mark, the event is published again on restart: delivery to OMS is at-least-once, keyed by
/// orderId + version.
/// </summary>
public sealed class OutboxDispatcher(
    IDbContextFactory<IntakeDbContext> dbFactory,
    IDecisionPublisher publisher,
    OutboxSignal signal,
    TimeProvider timeProvider,
    ILogger<OutboxDispatcher> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DispatchPendingAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Outbox dispatch failed; will retry");
            }

            try
            {
                await signal.WaitAsync(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public async Task<int> DispatchPendingAsync(CancellationToken ct)
    {
        var published = 0;
        while (true)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var batch = await db.Outbox
                .Where(o => o.PublishedAtUtc == null)
                .OrderBy(o => o.Id)
                .Take(100)
                .ToListAsync(ct);
            if (batch.Count == 0)
            {
                return published;
            }

            foreach (var message in batch)
            {
                await publisher.PublishAsync(message, ct);
                message.PublishedAtUtc = timeProvider.GetUtcNow();
                published++;
            }

            await db.SaveChangesAsync(ct);
            logger.LogInformation("Published {Count} decision event(s)", batch.Count);
        }
    }
}
