using Wallet.Domain.Accounts;

namespace Wallet.Domain.Tests.Accounts;

public class WalletAccountTests
{
    [Fact]
    public void TransferDebitsSourceAndCreditsRecipientOnlyOnce()
    {
        var source = FundedAccount(100m);
        var recipient = new WalletAccount(Guid.NewGuid(), "rub");
        var transferId = Guid.NewGuid();

        Assert.Equal(WalletOperationStatus.Reserved, source.Reserve(transferId, 30m, "rub").Status);
        Assert.Equal(100m, source.Balance);
        Assert.Equal(30m, source.ReservedBalance);
        Assert.Equal(70m, source.AvailableBalance);
        Assert.Equal(WalletOperationStatus.Reserved, source.Reserve(transferId, 30m, "RUB").Status);
        Assert.Equal(30m, source.ReservedBalance);

        var debit = source.Debit(transferId);
        var credit = recipient.Credit(transferId, 30m, "RUB");

        Assert.Equal(WalletOperationStatus.Debited, debit.Status);
        Assert.Equal(WalletOperationStatus.Credited, credit.Status);
        Assert.Equal(debit, source.Debit(transferId));
        Assert.Equal(debit, source.Reserve(transferId, 30m, "RUB"));
        Assert.Equal(credit, recipient.Credit(transferId, 30m, "rub"));
        Assert.Equal(70m, source.Balance);
        Assert.Equal(0m, source.ReservedBalance);
        Assert.Equal(30m, recipient.AvailableBalance);
    }

    [Fact]
    public void ReleaseRestoresAvailableBalanceWithoutCreatingAnotherReservation()
    {
        var account = FundedAccount(100m);
        var id = Guid.NewGuid();
        account.Reserve(id, 100m, "RUB");

        var release = account.Release(id);

        Assert.Equal(WalletOperationStatus.Released, release.Status);
        Assert.Equal(release, account.Release(id));
        Assert.Equal(release, account.Reserve(id, 100m, "RUB"));
        Assert.Throws<WalletOperationException>(() => account.Debit(id));
        Assert.Equal(100m, account.AvailableBalance);
        Assert.Equal(0m, account.ReservedBalance);
    }

    [Fact]
    public void RejectsReservationsThatExceedAvailableBalance()
    {
        var account = FundedAccount(100m);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        account.Reserve(first, 60m, "RUB");
        Assert.Throws<WalletOperationException>(() => account.Reserve(second, 41m, "RUB"));
        Assert.Null(account.FindOperation(second));
        account.Reserve(second, 40m, "RUB");
        account.Debit(first);

        Assert.Throws<WalletOperationException>(() => account.Release(first));
        Assert.Equal(40m, account.Balance);
        Assert.Equal(40m, account.ReservedBalance);
        Assert.Equal(0m, account.AvailableBalance);
    }

    [Fact]
    public void RejectsConflictingReusesOfOperationId()
    {
        var account = new WalletAccount(Guid.NewGuid(), "RUB");
        var credit = Guid.NewGuid();
        var hold = Guid.NewGuid();
        account.Credit(credit, 100m, "RUB");
        account.Reserve(hold, 20m, "RUB");

        Assert.Throws<WalletOperationException>(() => account.Credit(credit, 101m, "RUB"));
        Assert.Throws<WalletOperationException>(() => account.Reserve(credit, 100m, "RUB"));
        Assert.Throws<WalletOperationException>(() => account.Credit(hold, 20m, "RUB"));
        Assert.Throws<WalletOperationException>(() => account.Reserve(hold, 21m, "RUB"));
        Assert.Equal(100m, account.Balance);
        Assert.Equal(20m, account.ReservedBalance);
    }

    [Fact]
    public void RejectsEmptyIdsUnknownHoldsAndInvalidCurrencies()
    {
        Assert.Throws<ArgumentException>(() => new WalletAccount(Guid.Empty, "RUB"));
        Assert.Throws<ArgumentException>(() => new WalletAccount(Guid.NewGuid(), "РУБ"));
        var account = FundedAccount(100m);
        var id = Guid.NewGuid();

        Assert.Throws<ArgumentException>(() => account.Credit(Guid.Empty, 1m, "RUB"));
        Assert.Throws<ArgumentException>(() => account.Reserve(id, 1m, "USD"));
        Assert.Throws<WalletOperationException>(() => account.Debit(id));
        Assert.Throws<WalletOperationException>(() => account.Release(id));
        Assert.Null(account.FindOperation(id));
        Assert.Equal(100m, account.AvailableBalance);
    }

    [Fact]
    public void RejectsAmountsOutsideStoragePrecisionWithoutMutatingAccount()
    {
        var account = new WalletAccount(Guid.NewGuid(), "RUB");
        var id = Guid.NewGuid();
        const decimal limit = 9_999_999_999_999_999.99m;
        foreach (var amount in new[] { -1m, 0m, 0.001m, limit + 0.01m })
            Assert.Throws<ArgumentOutOfRangeException>(() => account.Credit(id, amount, "RUB"));

        Assert.Null(account.FindOperation(id));
        account.Credit(Guid.NewGuid(), limit, "RUB");
        Assert.Throws<WalletOperationException>(() => account.Credit(id, 0.01m, "RUB"));
        Assert.Null(account.FindOperation(id));
        Assert.Equal(limit, account.Balance);
    }

    [Fact]
    public void RestoreRejectsInconsistentBalanceAndDuplicateOperationIds()
    {
        var id = Guid.NewGuid();
        var credit = new WalletOperation(Guid.NewGuid(), 100m, WalletOperationStatus.Credited);
        var reserve = new WalletOperation(Guid.NewGuid(), 30m, WalletOperationStatus.Reserved);
        Assert.Throws<ArgumentException>(() => WalletAccount.Restore(id, "RUB", 101m, 30m, [credit, reserve]));
        Assert.Throws<ArgumentException>(() => WalletAccount.Restore(id, "RUB", 100m, 0m, [credit, reserve]));
        Assert.Throws<ArgumentException>(() => WalletAccount.Restore(id, "RUB", 200m, 0m, [credit, credit]));
    }

    [Fact]
    public void RefundIsIdempotentAndCannotDebitAgain()
    {
        var account = FundedAccount(100m);
        var id = Guid.NewGuid();
        account.Reserve(id, 30m, "RUB");
        Assert.Throws<WalletOperationException>(() => account.RefundDebit(id, 30m, "RUB"));
        account.Debit(id);
        Assert.Throws<WalletOperationException>(() => account.RefundDebit(id, 29m, "RUB"));
        var result = account.RefundDebit(id, 30m, "RUB");
        Assert.Equal(WalletOperationStatus.Refunded, result.Status);
        Assert.Equal(result, account.RefundDebit(id, 30m, "RUB"));
        Assert.Equal(result, account.Reserve(id, 30m, "RUB"));
        Assert.Throws<WalletOperationException>(() => account.Debit(id));
        Assert.Equal(100m, account.Balance);
        Assert.Equal(0m, account.ReservedBalance);
    }

    private static WalletAccount FundedAccount(decimal amount)
    {
        var account = new WalletAccount(Guid.NewGuid(), "RUB");
        account.Credit(Guid.NewGuid(), amount, "RUB");
        return account;
    }
}
