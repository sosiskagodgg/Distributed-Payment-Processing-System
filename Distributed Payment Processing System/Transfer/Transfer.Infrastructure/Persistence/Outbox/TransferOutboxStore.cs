using Microsoft.EntityFrameworkCore;

namespace Transfer.Infrastructure.Persistence.Outbox;

// Publication is deliberately separate from the transfer transaction.
// A relay must mark a row only after acknowledgement from the broker.
public sealed class TransferOutboxStore(TransferDbContext context, TimeProvider timeProvider)
{
    public async Task<IReadOnlyList<TransferOutboxMessage>> ReadPendingAsync(
        int batchSize, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(batchSize, 1000);

        return await context.Outbox.AsNoTracking()
            .Where(message => message.PublishedAt == null)
            .OrderBy(message => message.OccurredAt)
            .ThenBy(message => message.TransferVersion)
            .ThenBy(message => message.EventId)
            .Take(batchSize)
            .ToListAsync(cancellationToken);
    }

    public async Task MarkPublishedAsync(Guid eventId, CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        await context.Outbox
            .Where(message => message.EventId == eventId && message.PublishedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(message => message.PublishedAt, now),
                cancellationToken);
    }
}
