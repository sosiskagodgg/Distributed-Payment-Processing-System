namespace Transfer.Application.Abstractions.Wallet;

public enum WalletOperationState
{
    Reserved,
    Debited,
    Released,
    Credited,
    Refunded
}

public sealed record WalletOperationResult(Guid OperationId, decimal Amount, WalletOperationState Status);
