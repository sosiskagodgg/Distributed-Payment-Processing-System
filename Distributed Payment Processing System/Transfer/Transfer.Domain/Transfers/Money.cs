using Transfer.Domain.Common;
namespace Transfer.Domain.Transfers;

public sealed class Money : ValueObject
{
    // Transfer storage and the Wallet contract both use numeric(18,2).
    public const decimal MaximumAmount = 9_999_999_999_999_999.99m;

    public static bool IsSupportedAmount(decimal amount) =>
        amount > 0 && amount <= MaximumAmount && decimal.Round(amount, 2) == amount;

    public decimal Amount { get; }
    public string Currency { get; }

    public Money(decimal amount, string currency)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new DomainException("Валюта не может быть пустой");
        if (currency.Length != 3 || currency.Any(character => !char.IsAsciiLetter(character)))
            throw new DomainException("Код валюты должен состоять из трёх латинских букв.");

        if (amount <= 0) throw new DomainException($"Количество средств не может быть равно или меньше нуля {amount}");
        if (!IsSupportedAmount(amount))
            throw new DomainException("Сумма перевода должна укладываться в 16 цифр до запятой и 2 после неё.");

        this.Amount = amount;
        this.Currency = currency.ToUpperInvariant();
    }

    protected override IEnumerable<object?> GetEqualityComponents()
    {
        yield return Amount;
        yield return Currency;
    }
}

