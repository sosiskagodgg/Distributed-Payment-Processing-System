namespace Wallet.Domain.Accounts;

public enum WalletOperationStatus
{
    Reserved,
    Debited,
    Released,
    Credited
}

public sealed record WalletOperation(Guid OperationId, decimal Amount, WalletOperationStatus Status);
