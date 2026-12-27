namespace Wallet.Domain.Accounts;

public enum WalletOperationStatus
{
    Reserved,
    Debited,
    Released,
    Credited,
    Refunded
}

public sealed record WalletOperation(Guid OperationId, decimal Amount, WalletOperationStatus Status);
