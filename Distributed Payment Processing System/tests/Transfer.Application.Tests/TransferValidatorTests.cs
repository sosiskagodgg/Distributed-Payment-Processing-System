using Transfer.Application.Transfers.Commands.CreateTransfer;
using Transfer.Application.Transfers.Queries.GetTransferById;

namespace Transfer.Application.Tests;

public class TransferValidatorTests
{
    private readonly CreateTransferCommandValidator _createValidator = new();
    private readonly GetTransferByIdQueryValidator _getValidator = new();

    [Fact]
    public void CreateTransfer_ValidCommand_HasNoErrors()
    {
        Assert.True(_createValidator.Validate(CreateCommand()).IsValid);
    }

    [Theory]
    [InlineData(nameof(CreateTransferCommand.SenderAccountId))]
    [InlineData(nameof(CreateTransferCommand.RecipientAccountId))]
    [InlineData(nameof(CreateTransferCommand.IdempotencyKey))]
    public void CreateTransfer_EmptyId_ReturnsErrorForField(string field)
    {
        var command = CreateCommand();
        command = field switch
        {
            nameof(CreateTransferCommand.SenderAccountId) => command with { SenderAccountId = Guid.Empty },
            nameof(CreateTransferCommand.RecipientAccountId) => command with { RecipientAccountId = Guid.Empty },
            nameof(CreateTransferCommand.IdempotencyKey) => command with { IdempotencyKey = Guid.Empty },
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };

        Assert.Equal(field, Assert.Single(_createValidator.Validate(command).Errors).PropertyName);
    }

    [Fact]
    public void CreateTransfer_SameAccounts_ReturnsErrorForRecipient()
    {
        var command = CreateCommand();
        var result = _createValidator.Validate(command with { RecipientAccountId = command.SenderAccountId });

        Assert.Equal(nameof(CreateTransferCommand.RecipientAccountId), Assert.Single(result.Errors).PropertyName);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void CreateTransfer_NonPositiveAmount_ReturnsErrorForAmount(int amount)
    {
        var result = _createValidator.Validate(CreateCommand() with { Amount = amount });

        Assert.Equal(nameof(CreateTransferCommand.Amount), Assert.Single(result.Errors).PropertyName);
    }

    [Fact]
    public void CreateTransfer_StorageCompatibleAmounts_HaveNoErrors()
    {
        foreach (var amount in new[] { 0.0100m, 9_999_999_999_999_999.99m })
            Assert.True(_createValidator.Validate(CreateCommand() with { Amount = amount }).IsValid);
    }

    [Fact]
    public void CreateTransfer_ExcessPrecisionOrRange_ReturnsErrorForAmount()
    {
        foreach (var amount in new[] { 0.001m, 10_000_000_000_000_000m })
        {
            var result = _createValidator.Validate(CreateCommand() with { Amount = amount });
            Assert.Equal(nameof(CreateTransferCommand.Amount), Assert.Single(result.Errors).PropertyName);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("RU")]
    [InlineData("RUBB")]
    [InlineData("R1B")]
    public void CreateTransfer_InvalidCurrency_ReturnsErrorForCurrency(string currency)
    {
        var result = _createValidator.Validate(CreateCommand() with { Currency = currency });

        Assert.Equal(nameof(CreateTransferCommand.Currency), Assert.Single(result.Errors).PropertyName);
    }

    [Fact]
    public void GetTransfer_EmptyId_ReturnsErrorForId()
    {
        var result = _getValidator.Validate(new GetTransferByIdQuery(Guid.Empty));

        Assert.Equal(nameof(GetTransferByIdQuery.Id), Assert.Single(result.Errors).PropertyName);
    }

    [Fact]
    public void GetTransfer_ValidId_HasNoErrors()
    {
        Assert.True(_getValidator.Validate(new GetTransferByIdQuery(Guid.NewGuid())).IsValid);
    }

    private static CreateTransferCommand CreateCommand() =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 100.50m, "RUB");
}
