namespace Transfer.Infrastructure.Messaging;

public interface ITransferEventPublisher
{
    // Completes only after the broker has acknowledged persistence.
    Task PublishAsync(TransferStatusChangedEvent message, CancellationToken cancellationToken);
}
