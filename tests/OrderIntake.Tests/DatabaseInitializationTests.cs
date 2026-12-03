using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderIntake.Infrastructure;
using OrderIntake.Infrastructure.Persistence;

namespace OrderIntake.Tests;

public class DatabaseInitializationTests
{
    /// <summary>
    /// Under the Aspire AppHost the worker and the API start together and both initialize the same
    /// SQLite file. Schema creation must be atomic: nobody may fail, and nobody may return while
    /// another process is still half-way through creating the tables.
    /// </summary>
    [Fact]
    public async Task Concurrent_initialization_of_a_new_database_creates_the_full_schema_without_errors()
    {
        for (var round = 0; round < 10; round++)
        {
            var dir = Path.Combine(Path.GetTempPath(), "order-intake-tests", Guid.NewGuid().ToString("N"));
            var providers = Enumerable.Range(0, 6).Select(_ =>
            {
                var services = new ServiceCollection();
                services.AddIntakePersistence(new IntakeOptions
                {
                    CapacityConfigPath = TestData.DataPath("capacity-config.json"),
                    DatabasePath = Path.Combine(dir, "intake.db"),
                });
                return services.BuildServiceProvider();
            }).ToList();

            try
            {
                // Each initializer checks the schema is complete the moment it returns.
                await Task.WhenAll(providers.Select(sp => Task.Run(async () =>
                {
                    var factory = sp.GetRequiredService<IDbContextFactory<IntakeDbContext>>();
                    await DependencyInjection.InitializeDatabaseAsync(factory, reset: false);

                    await using var db = await factory.CreateDbContextAsync();
                    Assert.Equal(0, await db.ProcessedMessages.CountAsync());
                    Assert.Equal(0, await db.Orders.CountAsync());
                    Assert.Equal(0, await db.CommittedLoads.CountAsync());
                    Assert.Equal(0, await db.Outbox.CountAsync());
                })));
            }
            finally
            {
                foreach (var sp in providers) await sp.DisposeAsync();
                SqliteConnection.ClearAllPools();
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { /* best effort */ }
            }
        }
    }
}
