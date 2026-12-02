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
    /// Creates the schema and switches SQLite to WAL so API reads do not block the writer.
    /// The worker and the API both call this, possibly at the same moment (the Aspire AppHost starts
    /// them together); if both try to create the tables, the loser retries and finds them there.
    /// </summary>
    public static async Task InitializeDatabaseAsync(IDbContextFactory<IntakeDbContext> factory, bool reset, CancellationToken ct = default)
    {
        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            if (reset)
            {
                await db.Database.EnsureDeletedAsync(ct);
            }
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                await db.Database.EnsureCreatedAsync(ct);
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
                return;
            }
            catch (SqliteException) when (attempt < 5)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), ct);
            }
        }
    }
}
