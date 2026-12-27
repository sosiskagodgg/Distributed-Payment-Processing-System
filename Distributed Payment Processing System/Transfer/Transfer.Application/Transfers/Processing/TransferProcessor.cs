using Transfer.Application.Abstractions.Persistence;
using Transfer.Application.Abstractions.Wallet;
using Transfer.Domain.Transfers;
using TransferAggregate = Transfer.Domain.Transfers.Transfer;

namespace Transfer.Application.Transfers.Processing;

public sealed class TransferProcessor(
    ITransferRepository repository,
    IWalletClient wallet,
    TimeProvider timeProvider)
{
    // One persisted transition per call. Callers must use a fresh scope after a failure.
    public async Task AdvanceAsync(TransferId id, CancellationToken cancellationToken = default)
    {
        var transfer = await repository.GetByIdAsync(id, cancellationToken);
        if (transfer is null)
            return;

        switch (transfer.Status)
        {
            case TransferStatus.Created:
                transfer.StartProcessing(timeProvider.GetUtcNow());
                break;

            case TransferStatus.Processing:
                WalletOperationResult reservation;
                try
                {
                    reservation = await wallet.ReserveAsync(
                        transfer.SenderAccountId, id, transfer.Amount, cancellationToken);
                }
                catch (WalletRejectedException ex) when (ex.Code is "insufficient_funds" or "account_not_found")
                {
                    transfer.Reject(ex.Code, timeProvider.GetUtcNow());
                    break;
                }

                ValidateOperation(transfer, reservation);
                if (reservation.Status == WalletOperationState.Released)
                {
                    transfer.Reject("reservation_released", timeProvider.GetUtcNow());
                    break;
                }
                if (reservation.Status is not (WalletOperationState.Reserved or WalletOperationState.Debited))
                    throw new WalletOutcomeUnknownException("Unexpected reservation state.");

                transfer.MarkFundsReserved(timeProvider.GetUtcNow());
                // Debit may already have succeeded before a restart. Replay is safe.
                break;

            case TransferStatus.FundsReserved:
                var debit = await wallet.DebitAsync(transfer.SenderAccountId, id, cancellationToken);
                ValidateOperation(transfer, debit, WalletOperationState.Debited);
                transfer.MarkFundsDebited(timeProvider.GetUtcNow());
                break;

            case TransferStatus.FundsDebited:
                try
                {
                    var credit = await wallet.CreditAsync(
                        transfer.RecipientAccountId, id, transfer.Amount, cancellationToken);
                    ValidateOperation(transfer, credit, WalletOperationState.Credited);
                    transfer.Succeed(timeProvider.GetUtcNow());
                }
                catch (WalletRejectedException ex) when (ex.Code is "account_not_found" or "invalid_request"
                    or "balance_limit" or "credit_cancelled")
                {
                    // Persist the compensation intent first. Transport errors are not rejections.
                    transfer.StartCompensation(ex.Code, timeProvider.GetUtcNow());
                }
                break;

            case TransferStatus.CompensationPending:
                var outcome = await wallet.CompensateAsync(transfer.SenderAccountId,
                    transfer.RecipientAccountId, id, transfer.Amount, cancellationToken);
                ValidateOperation(transfer, outcome);
                if (outcome.Status == WalletOperationState.Refunded)
                    transfer.CompleteCompensation(timeProvider.GetUtcNow());
                else if (outcome.Status == WalletOperationState.Credited)
                    transfer.Succeed(timeProvider.GetUtcNow());
                else
                    throw new WalletOutcomeUnknownException("Unexpected compensation state.");
                break;

            default:
                return;
        }

        // No Transfer transaction is held across Wallet HTTP requests. Any uncertain
        // response or failed save leaves the last durable checkpoint available for replay.
        await repository.UpdateAsync(transfer, cancellationToken);
    }

    private static void ValidateOperation(TransferAggregate transfer, WalletOperationResult operation,
        WalletOperationState? expectedState = null)
    {
        if (operation.OperationId != transfer.Id.Value || operation.Amount != transfer.Amount.Amount
            || (expectedState.HasValue && operation.Status != expectedState.Value))
            throw new WalletOutcomeUnknownException("Wallet operation does not match the transfer.");
    }
}
