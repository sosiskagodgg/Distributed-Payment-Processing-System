namespace Transfer.Application.Abstractions.Wallet;

// A recognized business rejection returned by Wallet, not a network failure.
public sealed class WalletRejectedException(string code) : Exception($"Wallet rejected the command: {code}.")
{
    public string Code { get; } = code;
}

// The caller must not assume money was untouched. Retry using the same operation ID.
public sealed class WalletOutcomeUnknownException(string message, Exception? inner = null) : Exception(message, inner);
