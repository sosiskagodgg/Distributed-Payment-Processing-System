using Transfer.Domain.Common;
namespace Transfer.Domain.Transfers;

public sealed class Money : ValueObject
{
    public decimal Amount { get; }
    public string Currency { get; }

    public Money(decimal amount, string currency)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new DomainException("Валюта не может быть пустой");
        if (currency.Length != 3 || currency.Any(character => !char.IsAsciiLetter(character)))
            throw new DomainException("Код валюты должен состоять из трёх латинских букв.");

        if (amount <= 0) throw new DomainException($"Количество средств не может быть равно или меньше нуля {amount}");
        this.Amount = amount;
        this.Currency = currency.ToUpperInvariant();
    }

    protected override IEnumerable<object?> GetEqualityComponents()
    {
        yield return Amount;
        yield return Currency;
    }
}

