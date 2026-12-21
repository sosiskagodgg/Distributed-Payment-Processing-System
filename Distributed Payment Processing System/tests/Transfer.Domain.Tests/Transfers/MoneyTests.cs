using Transfer.Domain.Common;
using Transfer.Domain.Transfers;

namespace Transfer.Domain.Tests.Transfers;

public class MoneyTests
{
    [Fact]
    public void Constructor_WithValidData_CreatesMoney()
    {
        var money = new Money(100.50m, "rub");

        Assert.Equal(100.50m, money.Amount);
        Assert.Equal("RUB", money.Currency);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_WithNonPositiveAmount_ThrowsDomainException(decimal amount)
    {
        Assert.Throws<DomainException>(() =>
            new Money(amount, "RUB"));
    }

    [Fact]
    public void Constructor_WithStorageCompatibleAmount_PreservesExactValue()
    {
        Assert.Equal(0.01m, new Money(0.0100m, "RUB").Amount);
        Assert.Equal(Money.MaximumAmount, new Money(Money.MaximumAmount, "RUB").Amount);
    }

    [Fact]
    public void Constructor_WithExcessPrecisionOrRange_RejectsInsteadOfRounding()
    {
        Assert.Throws<DomainException>(() => new Money(1.001m, "RUB"));
        Assert.Throws<DomainException>(() => new Money(9_999_999_999_999_999.991m, "RUB"));
        Assert.Throws<DomainException>(() => new Money(10_000_000_000_000_000m, "RUB"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Constructor_WithEmptyCurrency_ThrowsDomainException(string? currency)
    {
        Assert.Throws<DomainException>(() =>
            new Money(100, currency!));
    }

    [Theory]
    [InlineData("RU")]
    [InlineData("RUBB")]
    public void Constructor_WithInvalidCurrencyLength_ThrowsDomainException(string currency)
    {
        Assert.Throws<DomainException>(() =>
            new Money(100, currency));
    }

    [Theory]
    [InlineData("R1B")]
    [InlineData("U D")]
    [InlineData(" RU")]
    [InlineData("RU ")]
    [InlineData("РУБ")]
    public void Constructor_WithNonLatinCurrencyCode_ThrowsDomainException(string currency)
    {
        Assert.Throws<DomainException>(() =>
            new Money(100, currency));
    }

    [Fact]
    public void Equals_WithSameAmountAndCurrency_ReturnsTrue()
    {
        var first = new Money(100, "RUB");
        var second = new Money(100, "rub");

        Assert.Equal(first, second);
        Assert.True(first == second);
    }

    [Fact]
    public void Equals_WithDifferentAmount_ReturnsFalse()
    {
        var first = new Money(100, "RUB");
        var second = new Money(200, "RUB");

        Assert.NotEqual(first, second);
        Assert.True(first != second);
    }

    [Fact]
    public void Equals_WithDifferentCurrency_ReturnsFalse()
    {
        var first = new Money(100, "RUB");
        var second = new Money(100, "USD");

        Assert.NotEqual(first, second);
    }
}
