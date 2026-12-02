using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderIntake.Domain.Configuration;
using OrderIntake.Infrastructure.Intake;
using OrderIntake.Infrastructure.Json;
using OrderIntake.Infrastructure.Persistence;
using OrderIntake.Infrastructure.Publishing;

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
}

public static class DependencyInjection
{
    /// <summary>Registers persistence, the intake processor and decision publishing. Paths must be absolute.</summary>
    public static IServiceCollection AddOrderIntake(this IServiceCollection services, IntakeOptions options)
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

        services.AddSingleton<IntakeProcessor>();
        services.AddSingleton<OutboxSignal>();
        services.AddSingleton<IDecisionPublisher>(new JsonLinesFilePublisher(options.DecisionsPath));
        services.AddSingleton<OutboxDispatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<OutboxDispatcher>());
        return services;
    }

    /// <summary>Creates the schema and switches SQLite to WAL so API reads do not block the writer.</summary>
    public static async Task InitializeDatabaseAsync(IDbContextFactory<IntakeDbContext> factory, bool reset, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (reset)
        {
            await db.Database.EnsureDeletedAsync(ct);
        }

        await db.Database.EnsureCreatedAsync(ct);
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
    }
}
