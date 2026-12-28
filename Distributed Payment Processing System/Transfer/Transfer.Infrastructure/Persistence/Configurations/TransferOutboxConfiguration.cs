using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Transfer.Infrastructure.Persistence.Outbox;

namespace Transfer.Infrastructure.Persistence.Configurations;

public sealed class TransferOutboxConfiguration : IEntityTypeConfiguration<TransferOutboxMessage>
{
    public void Configure(EntityTypeBuilder<TransferOutboxMessage> builder)
    {
        builder.ToTable("TransferOutbox");
        builder.HasKey(message => message.EventId);
        builder.Property(message => message.EventId).ValueGeneratedNever();
        builder.Property(message => message.Status).HasMaxLength(32).IsRequired();
        builder.HasIndex(message => new { message.TransferId, message.TransferVersion }).IsUnique();
        builder.HasIndex(message => new { message.OccurredAt, message.TransferVersion, message.EventId })
            .HasFilter("\"PublishedAt\" IS NULL");
    }
}
