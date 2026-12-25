using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Transfer.Application.Transfers.Processing;
using Transfer.Infrastructure.Persistence;
using Transfer.Infrastructure.Persistence.Repositories;
using TransferAggregate = Transfer.Domain.Transfers.Transfer;
using Npgsql;
using Transfer.Application.Abstractions.Wallet;
using Transfer.Domain.Transfers;
using Transfer.Infrastructure.Wallet;

namespace Transfer.Wallet.Tests;

public sealed class WalletContractTests : IAsyncLifetime
{
    private readonly string _schema = $"transfer_wallet_tests_{Guid.NewGuid():N}";
    private readonly string _key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private NpgsqlDataSource _database = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private string? _previousKey, _previousConnection;
    private const string KeyVariable = "Wallet__ServiceKey";
    private const string ConnectionVariable = "ConnectionStrings__WalletDatabase";

    public async Task InitializeAsync()
    {
        var testDatabase = Environment.GetEnvironmentVariable("ConnectionStrings__WalletTestDatabase")
            ?? throw new InvalidOperationException("Set ConnectionStrings__WalletTestDatabase.");
        var connection = new NpgsqlConnectionStringBuilder(testDatabase) { SearchPath = _schema, Pooling = false }.ConnectionString;
        _database = NpgsqlDataSource.Create(connection);
        await using var command = _database.CreateCommand($"CREATE SCHEMA \"{_schema}\"");
        await command.ExecuteNonQueryAsync();

        _previousKey = Environment.GetEnvironmentVariable(KeyVariable);
        _previousConnection = Environment.GetEnvironmentVariable(ConnectionVariable);
        Environment.SetEnvironmentVariable(KeyVariable, _key);
        Environment.SetEnvironmentVariable(ConnectionVariable, connection);
        _factory = new WebApplicationFactory<Program>();
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
            Environment.SetEnvironmentVariable(KeyVariable, _previousKey);
            Environment.SetEnvironmentVariable(ConnectionVariable, _previousConnection);
        }

        if (_database is not null)
        {
            await using var command = _database.CreateCommand($"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE");
            await command.ExecuteNonQueryAsync();
            await _database.DisposeAsync();
        }
    }

    [Fact]
    public async Task DebitResponseLostAfterCommit_TransferClientReplaysSameOperation()
    {
        using var setup = _factory.CreateClient();
        setup.DefaultRequestHeaders.Add("X-Wallet-Service-Key", _key);
        var sender = new AccountId(Guid.NewGuid());
        var receiver = new AccountId(Guid.NewGuid());
        foreach (var id in new[] { sender, receiver })
            (await setup.PutAsJsonAsync($"/accounts/{id.Value}", new { currency = "RUB" })).EnsureSuccessStatusCode();

        using var transport = new HttpClient(new LoseDebitResponseOnce(_factory.Server.CreateHandler()))
        { BaseAddress = setup.BaseAddress };
        transport.DefaultRequestHeaders.Add("X-Wallet-Service-Key", _key);
        IWalletClient wallet = new WalletHttpClient(transport);

        await wallet.CreditAsync(sender, TransferId.New(), new Money(100m, "RUB"));
        var transfer = TransferId.New();
        var amount = new Money(30m, "RUB");
        Assert.Equal(WalletOperationState.Reserved, (await wallet.ReserveAsync(sender, transfer, amount)).Status);
        await Assert.ThrowsAsync<WalletOutcomeUnknownException>(() => wallet.DebitAsync(sender, transfer));

        // Wallet really committed the debit; the response was discarded after that point.
        Assert.Equal(70m, await BalanceAsync(setup, sender));
        Assert.Equal(WalletOperationState.Debited, (await wallet.ReserveAsync(sender, transfer, amount)).Status);
        Assert.Equal(WalletOperationState.Debited, (await wallet.DebitAsync(sender, transfer)).Status);
        Assert.Equal(WalletOperationState.Credited, (await wallet.CreditAsync(receiver, transfer, amount)).Status);
        await wallet.CreditAsync(receiver, transfer, amount);

        Assert.Equal(70m, await BalanceAsync(setup, sender));
        Assert.Equal(30m, await BalanceAsync(setup, receiver));
        var rejection = await Assert.ThrowsAsync<WalletRejectedException>(() => wallet.ReserveAsync(sender, TransferId.New(), new Money(71m, "RUB")));
        Assert.Equal("insufficient_funds", rejection.Code);
    }

    [Theory]
    [InlineData("reserve")]
    [InlineData("debit")]
    [InlineData("credit")]
    public async Task Processor_ResumesFromPersistedStateAfterWalletResponseLoss(string lostAction)
    {
        using var setup = _factory.CreateClient();
        setup.DefaultRequestHeaders.Add("X-Wallet-Service-Key", _key);
        var sender = new AccountId(Guid.NewGuid());
        var receiver = new AccountId(Guid.NewGuid());
        foreach (var account in new[] { sender, receiver })
            (await setup.PutAsJsonAsync($"/accounts/{account.Value}", new { currency = "RUB" })).EnsureSuccessStatusCode();

        using var transport = new HttpClient(new LoseOperationResponseOnce(_factory.Server.CreateHandler(), lostAction))
        { BaseAddress = setup.BaseAddress };
        transport.DefaultRequestHeaders.Add("X-Wallet-Service-Key", _key);
        IWalletClient wallet = new WalletHttpClient(transport);
        await wallet.CreditAsync(sender, TransferId.New(), new Money(100m, "RUB"));

        await using var database = await TransferTestDatabase.CreateAsync();
        var id = TransferId.New();
        await database.SeedAsync(TransferAggregate.Create(id, sender, receiver,
            new IdempotencyKey(Guid.NewGuid()), new Money(30m, "RUB"), DateTimeOffset.UtcNow));

        var checkpoint = lostAction switch
        {
            "reserve" => TransferStatus.Processing,
            "debit" => TransferStatus.FundsReserved,
            _ => TransferStatus.FundsDebited
        };
        // Each advance uses a newly opened EF context, as after a process restart.
        await database.AdvanceAsync(id, wallet);
        for (var i = 0; i < 3 && await database.GetStatusAsync(id) != checkpoint; i++)
            await database.AdvanceAsync(id, wallet);
        Assert.Equal(checkpoint, await database.GetStatusAsync(id));

        await Assert.ThrowsAsync<WalletOutcomeUnknownException>(() => database.AdvanceAsync(id, wallet));
        Assert.Equal(checkpoint, await database.GetStatusAsync(id));
        if (lostAction is "debit" or "credit")
            Assert.Equal(70m, await BalanceAsync(setup, sender));
        if (lostAction == "credit")
            Assert.Equal(30m, await BalanceAsync(setup, receiver));

        for (var i = 0; i < 4; i++)
            await database.AdvanceAsync(id, wallet);
        Assert.Equal(TransferStatus.Succeeded, await database.GetStatusAsync(id));
        Assert.Equal(70m, await BalanceAsync(setup, sender));
        Assert.Equal(30m, await BalanceAsync(setup, receiver));
    }

    [Fact]
    public async Task Processor_RejectsInsufficientFundsButKeepsFailedCreditPending()
    {
        using var setup = _factory.CreateClient();
        setup.DefaultRequestHeaders.Add("X-Wallet-Service-Key", _key);
        var sender = new AccountId(Guid.NewGuid());
        var receiver = new AccountId(Guid.NewGuid());
        (await setup.PutAsJsonAsync($"/accounts/{sender.Value}", new { currency = "RUB" })).EnsureSuccessStatusCode();

        IWalletClient wallet = new WalletHttpClient(setup);
        await wallet.CreditAsync(sender, TransferId.New(), new Money(100m, "RUB"));
        await using var database = await TransferTestDatabase.CreateAsync();
        TransferAggregate NewTransfer(decimal amount) => TransferAggregate.Create(TransferId.New(), sender, receiver,
            new IdempotencyKey(Guid.NewGuid()), new Money(amount, "RUB"), DateTimeOffset.UtcNow);

        var rejected = NewTransfer(101m);
        await database.SeedAsync(rejected);
        await database.AdvanceAsync(rejected.Id, wallet);
        await database.AdvanceAsync(rejected.Id, wallet);
        Assert.Equal(TransferStatus.Rejected, await database.GetStatusAsync(rejected.Id));
        Assert.Equal(100m, await BalanceAsync(setup, sender));

        var pending = NewTransfer(30m);
        await database.SeedAsync(pending);
        for (var i = 0; i < 3; i++)
            await database.AdvanceAsync(pending.Id, wallet);
        var rejection = await Assert.ThrowsAsync<WalletRejectedException>(() => database.AdvanceAsync(pending.Id, wallet));
        Assert.Equal("account_not_found", rejection.Code);
        Assert.Equal(TransferStatus.FundsDebited, await database.GetStatusAsync(pending.Id));
        Assert.Equal(70m, await BalanceAsync(setup, sender));

        (await setup.PutAsJsonAsync($"/accounts/{receiver.Value}", new { currency = "RUB" })).EnsureSuccessStatusCode();
        await database.AdvanceAsync(pending.Id, wallet);
        Assert.Equal(TransferStatus.Succeeded, await database.GetStatusAsync(pending.Id));
        Assert.Equal(70m, await BalanceAsync(setup, sender));
        Assert.Equal(30m, await BalanceAsync(setup, receiver));
    }

    private sealed class TransferTestDatabase(NpgsqlDataSource dataSource, string schema, string connection) : IAsyncDisposable
    {
        public static async Task<TransferTestDatabase> CreateAsync()
        {
            var baseConnection = Environment.GetEnvironmentVariable("ConnectionStrings__TransferTestDatabase")
                ?? throw new InvalidOperationException("Set ConnectionStrings__TransferTestDatabase.");
            var schema = $"processor_tests_{Guid.NewGuid():N}";
            var connection = new NpgsqlConnectionStringBuilder(baseConnection) { SearchPath = schema, Pooling = false }.ConnectionString;
            var source = NpgsqlDataSource.Create(connection);
            var database = new TransferTestDatabase(source, schema, connection);
            try
            {
                await using var create = source.CreateCommand($"CREATE SCHEMA \"{schema}\"");
                await create.ExecuteNonQueryAsync();
                await using var context = database.Open();
                await context.Database.ExecuteSqlRawAsync(context.Database.GenerateCreateScript());
                return database;
            }
            catch
            {
                await database.DisposeAsync();
                throw;
            }
        }

        private TransferDbContext Open() => new(new DbContextOptionsBuilder<TransferDbContext>()
            .UseNpgsql(connection).Options);

        public async Task SeedAsync(TransferAggregate transfer)
        {
            await using var context = Open();
            await new TransferRepository(context, TimeProvider.System).CreateOrGetAsync(transfer);
        }

        public async Task AdvanceAsync(TransferId id, IWalletClient wallet)
        {
            await using var context = Open();
            var processor = new TransferProcessor(new TransferRepository(context, TimeProvider.System), wallet, TimeProvider.System);
            await processor.AdvanceAsync(id);
        }

        public async Task<TransferStatus> GetStatusAsync(TransferId id)
        {
            await using var context = Open();
            return (await context.Transfers.FindAsync(id))!.Status;
        }

        public async ValueTask DisposeAsync()
        {
            await using var drop = dataSource.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
            await drop.ExecuteNonQueryAsync();
            await dataSource.DisposeAsync();
        }
    }

    private sealed class LoseOperationResponseOnce(HttpMessageHandler inner, string action) : DelegatingHandler(inner)
    {
        private bool _armed;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            // The initial funding credit is not part of the transfer.
            if (!_armed)
            {
                _armed = true;
                return response;
            }
            if (request.RequestUri!.AbsolutePath.EndsWith("/" + action) && response.IsSuccessStatusCode)
            {
                action = "";
                response.Dispose();
                throw new HttpRequestException("Simulated connection loss after Wallet commit.");
            }
            return response;
        }
    }

    private static async Task<decimal> BalanceAsync(HttpClient client, AccountId id)
    {
        var balance = await client.GetFromJsonAsync<JsonElement>($"/accounts/{id.Value}");
        return balance.GetProperty("balance").GetDecimal();
    }

    private sealed class LoseDebitResponseOnce(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private bool _lost;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (!_lost && request.RequestUri!.AbsolutePath.EndsWith("/debit") && response.IsSuccessStatusCode)
            {
                _lost = true;
                response.Dispose();
                throw new HttpRequestException("Simulated connection loss after commit.");
            }
            return response;
        }
    }
}
