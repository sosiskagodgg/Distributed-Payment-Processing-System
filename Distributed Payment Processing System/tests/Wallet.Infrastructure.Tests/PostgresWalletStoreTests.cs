using Npgsql;
using Wallet.Domain.Accounts;
using Wallet.Infrastructure.Persistence;

namespace Wallet.Infrastructure.Tests;

public sealed class PostgresWalletStoreTests : IAsyncLifetime
{
    private readonly string _schema = $"wallet_tests_{Guid.NewGuid():N}";
    private string _connectionString = null!;
    private NpgsqlDataSource _dataSource = null!;
    private PostgresWalletStore Store => new(_dataSource);

    public async Task InitializeAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__WalletTestDatabase")
            ?? throw new InvalidOperationException("Set ConnectionStrings__WalletTestDatabase.");
        _connectionString = new NpgsqlConnectionStringBuilder(connectionString)
        {
            SearchPath = _schema,
            Pooling = false
        }.ConnectionString;
        _dataSource = NpgsqlDataSource.Create(_connectionString);
        await ExecuteSqlAsync($"CREATE SCHEMA \"{_schema}\"");
        await Store.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        if (_dataSource is null) return;
        await ExecuteSqlAsync($"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE");
        await _dataSource.DisposeAsync();
    }

    [Fact]
    public async Task LostDebitResponse_ReplayingInNewStore_DebitsOnce()
    {
        var accountId = await FundedAccountAsync();
        var operationId = Guid.NewGuid();
        await Store.ReserveAsync(accountId, operationId, 30m, "RUB");
        // The transaction commits, but the caller loses the response.
        await Store.DebitAsync(accountId, operationId);

        await using var freshSource = NpgsqlDataSource.Create(_connectionString);
        var freshStore = new PostgresWalletStore(freshSource);
        var result = await freshStore.DebitAsync(accountId, operationId);
        Assert.Equal(WalletOperationStatus.Debited, result.Status);
        Assert.Equal(70m, (await freshStore.GetBalanceAsync(accountId))!.Balance);
        Assert.Equal(0m, (await freshStore.GetBalanceAsync(accountId))!.ReservedBalance);
        Assert.Equal(2, await CountOperationsAsync(accountId)); // initial credit and debit
    }

    [Fact]
    public async Task FailedOperationWrite_RollsBackBalanceAndAllowsRetry()
    {
        var accountId = await FundedAccountAsync();
        var operationId = Guid.NewGuid();
        await Store.ReserveAsync(accountId, operationId, 30m, "RUB");
        await ExecuteSqlAsync("""
            ALTER TABLE wallet_operations ADD CONSTRAINT reject_debit CHECK (status <> 'Debited')
            """);
        await Assert.ThrowsAsync<PostgresException>(() => Store.DebitAsync(accountId, operationId));

        var balance = (await Store.GetBalanceAsync(accountId))!;
        Assert.Equal(100m, balance.Balance);
        Assert.Equal(30m, balance.ReservedBalance);

        await ExecuteSqlAsync("ALTER TABLE wallet_operations DROP CONSTRAINT reject_debit");
        Assert.Equal(WalletOperationStatus.Debited, (await Store.DebitAsync(accountId, operationId)).Status);
        Assert.Equal(70m, (await Store.GetBalanceAsync(accountId))!.Balance);
    }

    [Fact]
    public async Task ConcurrentReservations_CannotOverdrawAccount()
    {
        var accountId = await FundedAccountAsync();
        async Task<bool> TryReserveAsync()
        {
            try
            {
                await Store.ReserveAsync(accountId, Guid.NewGuid(), 80m, "RUB");
                return true;
            }
            catch (InvalidOperationException ex) when (ex.Message == "Недостаточно доступных средств.")
            {
                return false;
            }
        }

        var results = await Task.WhenAll(TryReserveAsync(), TryReserveAsync());
        Assert.Single(results, success => success);
        var balance = (await Store.GetBalanceAsync(accountId))!;
        Assert.Equal(100m, balance.Balance);
        Assert.Equal(80m, balance.ReservedBalance);
        Assert.Equal(20m, balance.AvailableBalance);
        Assert.Equal(2, await CountOperationsAsync(accountId));
    }

    [Fact]
    public async Task ConcurrentDuplicateCredit_ChangesBalanceOnce()
    {
        var accountId = await FundedAccountAsync();
        var operationId = Guid.NewGuid();
        var results = await Task.WhenAll(
            Store.CreditAsync(accountId, operationId, 20m, "RUB"),
            Store.CreditAsync(accountId, operationId, 20m, "rub"));
        Assert.Equal(results[0], results[1]);
        Assert.Equal(120m, (await Store.GetBalanceAsync(accountId))!.Balance);
        Assert.Equal(2, await CountOperationsAsync(accountId));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Store.CreditAsync(accountId, operationId, 21m, "RUB"));
        Assert.Equal(120m, (await Store.GetBalanceAsync(accountId))!.Balance);
    }

    [Fact]
    public async Task ReleasedReservation_CannotBeCreatedOrDebitedAgain()
    {
        var accountId = await FundedAccountAsync();
        var operationId = Guid.NewGuid();
        await Store.ReserveAsync(accountId, operationId, 100m, "RUB");
        var released = await Store.ReleaseAsync(accountId, operationId);
        Assert.Equal(released, await Store.ReserveAsync(accountId, operationId, 100m, "RUB"));
        Assert.Equal(released, await Store.ReleaseAsync(accountId, operationId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Store.DebitAsync(accountId, operationId));
        Assert.Equal(100m, (await Store.GetBalanceAsync(accountId))!.AvailableBalance);
    }

    private async Task<Guid> FundedAccountAsync()
    {
        var accountId = Guid.NewGuid();
        await Store.CreateAccountAsync(accountId, "rub");
        await Store.CreditAsync(accountId, Guid.NewGuid(), 100m, "RUB");
        return accountId;
    }

    private async Task<int> CountOperationsAsync(Guid accountId)
    {
        await using var command = _dataSource.CreateCommand("SELECT count(*) FROM wallet_operations WHERE account_id = @id");
        command.Parameters.AddWithValue("id", accountId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task ExecuteSqlAsync(string sql)
    {
        await using var command = _dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }
}
