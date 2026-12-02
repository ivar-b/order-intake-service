using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OrderIntake.Domain.Configuration;
using OrderIntake.Domain.Orders;
using OrderIntake.Infrastructure;
using OrderIntake.Infrastructure.Intake;
using OrderIntake.Infrastructure.Json;
using OrderIntake.Infrastructure.Persistence;

namespace OrderIntake.Tests;

internal static class TestData
{
    public static string DataPath(string file) => Path.Combine(AppContext.BaseDirectory, "data", file);

    public static CapacityCatalog SampleCatalog() =>
        new(IntakeJson.LoadCapacityConfig(DataPath("capacity-config.json")));

    public static OrderMessage Order(
        string messageId,
        string orderId,
        string sentAtUtc,
        string shipDate,
        int qty = 1,
        string storeId = "101",
        string carrier = "PARCEL",
        int version = 1,
        string type = OrderMessageTypes.OrderCreated) =>
        new(messageId, type, orderId, version, DateTimeOffset.Parse(sentAtUtc),
            new OrderPayload(storeId, carrier, DateOnly.Parse(shipDate), [new OrderLine("SKU-1", qty)]));
}

/// <summary>A processor over a fresh SQLite file database, deleted on dispose.</summary>
internal sealed class IntakeFixture : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "order-intake-tests", Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider _services;

    private IntakeFixture(CapacityConfig? config)
    {
        Directory.CreateDirectory(_dir);
        var configPath = TestData.DataPath("capacity-config.json");
        if (config is not null)
        {
            configPath = Path.Combine(_dir, "capacity-config.json");
            File.WriteAllText(configPath, System.Text.Json.JsonSerializer.Serialize(config, IntakeJson.Options));
        }

        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddIntakeProcessing(new IntakeOptions
        {
            CapacityConfigPath = configPath,
            DatabasePath = Path.Combine(_dir, "intake.db"),
            DecisionsPath = Path.Combine(_dir, "decisions.jsonl"),
        });
        _services = services.BuildServiceProvider();
    }

    public static async Task<IntakeFixture> CreateAsync(CapacityConfig? config = null)
    {
        var fixture = new IntakeFixture(config);
        await DependencyInjection.InitializeDatabaseAsync(fixture.DbFactory, reset: true);
        return fixture;
    }

    public string DatabasePath => Path.Combine(_dir, "intake.db");

    public IntakeProcessor Processor => _services.GetRequiredService<IntakeProcessor>();

    public Infrastructure.Queries.CapacityQueryService Query =>
        _services.GetRequiredService<Infrastructure.Queries.CapacityQueryService>();

    /// <summary>Processes the sample message file in arrival order.</summary>
    public async Task ProcessSampleMessagesAsync()
    {
        foreach (var (message, _) in IntakeJson.LoadMessages(TestData.DataPath("order-messages.json")))
        {
            await Processor.ProcessAsync(message!);
        }
    }

    public IDbContextFactory<IntakeDbContext> DbFactory => _services.GetRequiredService<IDbContextFactory<IntakeDbContext>>();

    public async Task<(int Orders, int Items)> LoadAsync(string storeId, string shipDate)
    {
        await using var db = await DbFactory.CreateDbContextAsync();
        var date = DateOnly.Parse(shipDate);
        var load = await db.CommittedLoads.SingleOrDefaultAsync(l => l.StoreId == storeId && l.ShipDate == date);
        return (load?.Orders ?? 0, load?.Items ?? 0);
    }

    public async Task<int> OutboxCountAsync()
    {
        await using var db = await DbFactory.CreateDbContextAsync();
        return await db.Outbox.CountAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best effort */ }
    }
}
