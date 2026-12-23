namespace Wallet.Domain.Accounts;

public sealed class WalletOperationException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}
