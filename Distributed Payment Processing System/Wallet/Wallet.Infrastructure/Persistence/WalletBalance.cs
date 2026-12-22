namespace Wallet.Infrastructure.Persistence;

public sealed record WalletBalance(Guid AccountId, string Currency, decimal Balance, decimal ReservedBalance)
{
    public decimal AvailableBalance => Balance - ReservedBalance;
}
