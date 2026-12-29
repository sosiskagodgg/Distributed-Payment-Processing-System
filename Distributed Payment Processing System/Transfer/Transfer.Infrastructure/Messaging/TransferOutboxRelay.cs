using Transfer.Infrastructure.Persistence.Outbox;

namespace Transfer.Infrastructure.Messaging;

public sealed class TransferOutboxRelay(
    TransferOutboxStore store,
    ITransferEventPublisher publisher)
{
    public async Task<int> PublishBatchAsync(int batchSize, CancellationToken cancellationToken = default)
    {
        var pending = await store.ReadPendingAsync(batchSize, cancellationToken);
        var published = 0;
        foreach (var row in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await publisher.PublishAsync(TransferStatusChangedEvent.FromOutbox(row), cancellationToken);
            // A crash here leaves the row pending. The next attempt publishes
            // the same EventId, not a new business event.
            await store.MarkPublishedAsync(row.EventId, cancellationToken);
            published++;
        }

        return published;
    }
}
