using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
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
