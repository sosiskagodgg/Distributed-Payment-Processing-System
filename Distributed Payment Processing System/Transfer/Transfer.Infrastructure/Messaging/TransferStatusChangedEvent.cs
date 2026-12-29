using Transfer.Infrastructure.Persistence.Outbox;

namespace Transfer.Infrastructure.Messaging;

public sealed record TransferStatusChangedEvent(
    int SchemaVersion,
    Guid EventId,
    Guid TransferId,
    long TransferVersion,
    string Status,
    DateTimeOffset OccurredAt)
{
    internal static TransferStatusChangedEvent FromOutbox(TransferOutboxMessage message) =>
        new(1, message.EventId, message.TransferId, message.TransferVersion,
            message.Status, message.OccurredAt);
}
