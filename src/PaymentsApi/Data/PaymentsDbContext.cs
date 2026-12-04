using Microsoft.EntityFrameworkCore;
using PaymentsApi.Domain;

namespace PaymentsApi.Data;

public class PaymentsDbContext(DbContextOptions<PaymentsDbContext> options) : DbContext(options)
{
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();
    public DbSet<WebhookEvent> WebhookEvents => Set<WebhookEvent>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<ProcessedMessage> ProcessedMessages => Set<ProcessedMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Payment>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.ClientId).HasMaxLength(64).IsRequired();
            e.Property(p => p.Currency).HasMaxLength(3).IsFixedLength().IsRequired();
            e.Property(p => p.Reference).HasMaxLength(64);
            e.Property(p => p.Status).HasConversion<string>().HasMaxLength(32);
            // Status is a concurrency token: "UPDATE ... WHERE Id = @id AND Status = @old" lets only one of two
            // simultaneous transitions succeed.
            e.Property(p => p.Status).IsConcurrencyToken();
            e.HasIndex(p => p.ClientId);
        });

        modelBuilder.Entity<IdempotencyRecord>(e =>
        {
            e.HasKey(r => r.Id);
            e.Property(r => r.ClientId).HasMaxLength(64).IsRequired();
            e.Property(r => r.IdempotencyKey).HasMaxLength(255).IsRequired();
            e.Property(r => r.RequestHash).HasMaxLength(64).IsRequired();
            e.Property(r => r.ResponseBody).IsRequired();
            // The unique index is what makes concurrent duplicates safe: the database lets only one insert win.
            e.HasIndex(r => new { r.ClientId, r.IdempotencyKey }).IsUnique();
            e.HasIndex(r => r.ExpiresAt);
        });

        modelBuilder.Entity<WebhookEvent>(e =>
        {
            e.HasKey(w => w.Id);
            e.Property(w => w.EventId).HasMaxLength(128).IsRequired();
            e.Property(w => w.Type).HasMaxLength(64).IsRequired();
            // One row per bank event id: a redelivered event cannot be processed twice.
            e.HasIndex(w => w.EventId).IsUnique();
        });

        modelBuilder.Entity<OutboxMessage>(e =>
        {
            e.HasKey(o => o.Id);
            e.Property(o => o.Type).HasMaxLength(64).IsRequired();
            e.Property(o => o.Payload).IsRequired();
            e.Property(o => o.LastError).HasMaxLength(500);
            e.HasIndex(o => new { o.ProcessedAt, o.NextAttemptAt });
        });

        modelBuilder.Entity<ProcessedMessage>(e =>
        {
            e.HasKey(m => m.MessageId);
            e.Property(m => m.MessageId).HasMaxLength(128);
        });
    }
}
