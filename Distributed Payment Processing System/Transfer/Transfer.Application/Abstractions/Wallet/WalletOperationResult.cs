namespace Transfer.Application.Abstractions.Wallet;

public enum WalletOperationState
{
    Reserved,
    Debited,
    Released,
    Credited
}

public sealed record WalletOperationResult(Guid OperationId, decimal Amount, WalletOperationState Status);
