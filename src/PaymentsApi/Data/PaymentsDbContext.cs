using Microsoft.EntityFrameworkCore;
using PaymentsApi.Domain;

namespace PaymentsApi.Data;

public class PaymentsDbContext(DbContextOptions<PaymentsDbContext> options) : DbContext(options)
{
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Payment>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.ClientId).HasMaxLength(64).IsRequired();
            e.Property(p => p.Currency).HasMaxLength(3).IsFixedLength().IsRequired();
            e.Property(p => p.Reference).HasMaxLength(64);
            e.Property(p => p.Status).HasConversion<string>().HasMaxLength(32);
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
    }
}
