using Microsoft.EntityFrameworkCore;
using Transfer.Infrastructure.Persistence.Outbox;
using TransferEntity = Transfer.Domain.Transfers.Transfer;
namespace Transfer.Infrastructure.Persistence;

public sealed class TransferDbContext : DbContext
{
    public TransferDbContext(
        DbContextOptions<TransferDbContext> options): base(options) { }

    public DbSet<TransferEntity> Transfers => Set<TransferEntity>();
    public DbSet<TransferOutboxMessage> Outbox => Set<TransferOutboxMessage>();
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.ApplyConfigurationsFromAssembly(
            typeof(TransferDbContext).Assembly);
    }
}

