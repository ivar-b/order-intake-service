using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderIntake.Domain.Configuration;
using OrderIntake.Infrastructure.Intake;
using OrderIntake.Infrastructure.Json;
using OrderIntake.Infrastructure.Persistence;
using OrderIntake.Infrastructure.Publishing;
using OrderIntake.Infrastructure.Queries;

namespace OrderIntake.Infrastructure;

public sealed class IntakeOptions
{
    public const string Section = "Intake";

    public string CapacityConfigPath { get; set; } = "data/capacity-config.json";
    public string MessagesPath { get; set; } = "data/order-messages.json";
    public string DatabasePath { get; set; } = "output/intake.db";
    public string DecisionsPath { get; set; } = "output/decisions.jsonl";

    /// <summary>Delete the database on startup so a demo run starts from an empty state.</summary>
    public bool ResetDatabaseOnStart { get; set; }

    /// <summary>Number of partitions consumed in parallel.</summary>
    public int MaxConcurrency { get; set; } = 4;

    /// <summary>Makes relative paths absolute against <paramref name="root"/>; absolute paths are kept.</summary>
    public IntakeOptions ResolvePaths(string root)
    {
        CapacityConfigPath = Path.GetFullPath(CapacityConfigPath, root);
        MessagesPath = Path.GetFullPath(MessagesPath, root);
        DatabasePath = Path.GetFullPath(DatabasePath, root);
        DecisionsPath = Path.GetFullPath(DecisionsPath, root);
        return this;
    }

    /// <summary>
    /// Hosts run from <c>src/&lt;Project&gt;</c>; relative paths in config are relative to the repository root
    /// two levels up, so <c>dotnet run --project src/...</c> works from anywhere.
    /// </summary>
    public static string RepositoryRootFrom(string contentRootPath) =>
        Path.GetFullPath(Path.Combine(contentRootPath, "..", ".."));
}

public static class DependencyInjection
{
    /// <summary>Capacity configuration and the SQLite store. Shared by the intake worker and the read API.</summary>
    public static IServiceCollection AddIntakePersistence(this IServiceCollection services, IntakeOptions options)
    {
        services.AddSingleton(options);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new CapacityCatalog(IntakeJson.LoadCapacityConfig(options.CapacityConfigPath)));

        Directory.CreateDirectory(Path.GetDirectoryName(options.DatabasePath)!);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = options.DatabasePath,
            DefaultTimeout = 30, // seconds to wait on SQLITE_BUSY while another writer holds the lock
        }.ToString();
        services.AddDbContextFactory<IntakeDbContext>(o => o.UseSqlite(connectionString));
        services.AddSingleton<CapacityQueryService>();
        return services;
    }

    /// <summary>The intake processor and decision publishing (outbox dispatcher runs as a hosted service).</summary>
    public static IServiceCollection AddIntakeProcessing(this IServiceCollection services, IntakeOptions options)
    {
        services.AddIntakePersistence(options);
        services.AddSingleton<IntakeProcessor>();
        services.AddSingleton<OutboxSignal>();
        services.AddSingleton<IDecisionPublisher>(new JsonLinesFilePublisher(options.DecisionsPath));
        services.AddSingleton<OutboxDispatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<OutboxDispatcher>());
        return services;
    }

    /// <summary>
    /// Creates the schema if it is missing and switches SQLite to WAL so API reads do not block the writer.
    /// <para>
    /// The worker and the API both call this, possibly at the same moment (the Aspire AppHost starts them
    /// together). <c>EnsureCreated</c> is check-then-create without a lock, so two processes can both
    /// decide to create the tables; one then fails with "table already exists", and the other can return
    /// while the schema is still half-built. Instead, the whole schema is created in one
    /// <c>BEGIN IMMEDIATE</c> transaction: the second process waits for the write lock, then sees the tables.
    /// SQLite DDL is transactional, so the schema appears all at once or not at all.
    /// </para>
    /// </summary>
    public static async Task InitializeDatabaseAsync(IDbContextFactory<IntakeDbContext> factory, bool reset, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (reset)
        {
            await db.Database.EnsureDeletedAsync(ct);
        }

        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using (var tx = await db.Database.BeginTransactionAsync(ct)) // BEGIN IMMEDIATE: waits for the write lock
            {
                var tables = await db.Database
                    .SqlQueryRaw<int>("SELECT COUNT(*) AS \"Value\" FROM sqlite_master WHERE type = 'table' AND name = 'ProcessedMessages'")
                    .SingleAsync(ct);
                if (tables == 0)
                {
                    await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript(), ct);
                }

                await tx.CommitAsync(ct);
            }

            // Persistent per database file; a no-op once set. Must run outside a transaction.
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}
