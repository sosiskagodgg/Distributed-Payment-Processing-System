using Transfer.Domain.Transfers;

namespace Transfer.Application.Abstractions.Wallet;

public interface IWalletClient
{
    Task<WalletOperationResult> ReserveAsync(AccountId accountId, TransferId operationId, Money amount, CancellationToken cancellationToken = default);
    Task<WalletOperationResult> DebitAsync(AccountId accountId, TransferId operationId, CancellationToken cancellationToken = default);
    Task<WalletOperationResult> ReleaseAsync(AccountId accountId, TransferId operationId, CancellationToken cancellationToken = default);
    Task<WalletOperationResult> CompensateAsync(AccountId senderId, AccountId recipientId, TransferId operationId, Money amount, CancellationToken cancellationToken = default);
    Task<WalletOperationResult> CreditAsync(AccountId accountId, TransferId operationId, Money amount, CancellationToken cancellationToken = default);
}
