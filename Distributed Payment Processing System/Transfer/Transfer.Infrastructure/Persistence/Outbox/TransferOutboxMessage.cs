using TransferAggregate = Transfer.Domain.Transfers.Transfer;

namespace Transfer.Infrastructure.Persistence.Outbox;

public sealed class TransferOutboxMessage
{
    private TransferOutboxMessage() { }

    public Guid EventId { get; private set; }
    public Guid TransferId { get; private set; }
    public long TransferVersion { get; private set; }
    public string Status { get; private set; } = null!;
    public DateTimeOffset OccurredAt { get; private set; }
    public DateTimeOffset? PublishedAt { get; private set; }

    internal static TransferOutboxMessage FromTransfer(TransferAggregate transfer) => new()
    {
        EventId = Guid.NewGuid(),
        TransferId = transfer.Id.Value,
        TransferVersion = transfer.Version,
        Status = transfer.Status.ToString(),
        OccurredAt = transfer.UpdatedAt
    };
}
