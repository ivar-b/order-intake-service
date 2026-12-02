using Microsoft.EntityFrameworkCore;

namespace OrderIntake.Infrastructure.Persistence;

public sealed class IntakeDbContext(DbContextOptions<IntakeDbContext> options) : DbContext(options)
{
    public DbSet<OrderRecord> Orders => Set<OrderRecord>();
    public DbSet<ProcessedMessage> ProcessedMessages => Set<ProcessedMessage>();
    public DbSet<CommittedLoadRecord> CommittedLoads => Set<CommittedLoadRecord>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<OrderRecord>(e =>
        {
            e.HasKey(o => o.OrderId);
            e.Property(o => o.Status).HasConversion<string>();
            e.HasIndex(o => new { o.StoreId, o.ShipDate });
        });

        modelBuilder.Entity<ProcessedMessage>(e => e.HasKey(m => m.MessageId));

        modelBuilder.Entity<CommittedLoadRecord>(e => e.HasKey(l => new { l.StoreId, l.ShipDate }));

        modelBuilder.Entity<OutboxMessage>(e =>
        {
            e.HasKey(o => o.Id);
            e.HasIndex(o => o.PublishedAtUtc);
        });
    }
}
