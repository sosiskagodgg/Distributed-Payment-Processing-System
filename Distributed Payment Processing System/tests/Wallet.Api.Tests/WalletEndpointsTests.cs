using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;

namespace Wallet.Api.Tests;

public sealed class WalletEndpointsTests : IAsyncLifetime
{
    private const string KeyName = "Wallet__ServiceKey";
    private const string DatabaseName = "ConnectionStrings__WalletDatabase";
    private readonly string _schema = $"wallet_api_tests_{Guid.NewGuid():N}";
    private readonly string _key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private NpgsqlDataSource _database = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private string? _oldKey, _oldDatabase;

    public async Task InitializeAsync()
    {
        var baseConnection = Environment.GetEnvironmentVariable("ConnectionStrings__WalletTestDatabase")
            ?? throw new InvalidOperationException("Set ConnectionStrings__WalletTestDatabase.");
        var connection = new NpgsqlConnectionStringBuilder(baseConnection)
        { SearchPath = _schema, Pooling = false }.ConnectionString;

        _database = NpgsqlDataSource.Create(connection);
        await using var command = _database.CreateCommand($"CREATE SCHEMA \"{_schema}\"");
        await command.ExecuteNonQueryAsync();

        _oldKey = Environment.GetEnvironmentVariable(KeyName);
        _oldDatabase = Environment.GetEnvironmentVariable(DatabaseName);
        Environment.SetEnvironmentVariable(KeyName, _key);
        Environment.SetEnvironmentVariable(DatabaseName, connection);
        _factory = new WebApplicationFactory<Program>();
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
            Environment.SetEnvironmentVariable(KeyName, _oldKey);
            Environment.SetEnvironmentVariable(DatabaseName, _oldDatabase);
        }
        if (_database is not null)
        {
            await using var command = _database.CreateCommand($"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE");
            await command.ExecuteNonQueryAsync();
            await _database.DisposeAsync();
        }
    }

    [Fact]
    public async Task MoneyEndpointsRequireServiceKey()
    {
        using var client = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PutAsJsonAsync($"/accounts/{Guid.NewGuid()}", new { currency = "RUB" })).StatusCode);
        client.DefaultRequestHeaders.Add("X-Wallet-Service-Key", "incorrect");
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.GetAsync($"/accounts/{Guid.NewGuid()}")).StatusCode);
    }

    [Fact]
    public async Task AccountCreationAndTransferCommandsAreRepeatableOverHttp()
    {
        using var client = AuthorizedClient();
        var source = $"/accounts/{Guid.NewGuid()}";
        var recipient = $"/accounts/{Guid.NewGuid()}";
        var funding = $"{source}/operations/{Guid.NewGuid()}/credit";
        var transfer = Guid.NewGuid();
        var sourceOperation = $"{source}/operations/{transfer}";
        var recipientOperation = $"{recipient}/operations/{transfer}";

        (await client.PutAsJsonAsync(source, new { currency = "rub" })).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync(recipient, new { currency = "RUB" })).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync(funding, new { currency = "RUB", amount = 100m })).EnsureSuccessStatusCode();
        // Recreating an account must not reset its balance.
        var account = await ReadAsync(await client.PutAsJsonAsync(source, new { currency = "RUB" }));
        Assert.Equal(100m, account.GetProperty("balance").GetDecimal());

        (await client.PutAsJsonAsync($"{sourceOperation}/reserve", new { currency = "RUB", amount = 30m })).EnsureSuccessStatusCode();
        (await client.PutAsync($"{sourceOperation}/debit", null)).EnsureSuccessStatusCode();
        (await client.PutAsync($"{sourceOperation}/debit", null)).EnsureSuccessStatusCode();
        var credit = new { currency = "RUB", amount = 30m };
        (await client.PutAsJsonAsync($"{recipientOperation}/credit", credit)).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync($"{recipientOperation}/credit", credit)).EnsureSuccessStatusCode();

        var sourceBalance = await ReadAsync(await client.GetAsync(source));
        Assert.Equal(70m, sourceBalance.GetProperty("balance").GetDecimal());
        Assert.Equal(0m, sourceBalance.GetProperty("reservedBalance").GetDecimal());
        Assert.Equal(30m, (await ReadAsync(await client.GetAsync(recipient))).GetProperty("balance").GetDecimal());
    }

    [Fact]
    public async Task RejectedOperationsReturnStableErrorCodes()
    {
        using var client = AuthorizedClient();
        var account = $"/accounts/{Guid.NewGuid()}";
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(account)).StatusCode);
        (await client.PutAsJsonAsync(account, new { currency = "RUB" })).EnsureSuccessStatusCode();
        var conflict = await client.PutAsJsonAsync(account, new { currency = "USD" });
        await AssertErrorAsync(conflict, HttpStatusCode.Conflict, "account_conflict");

        var operation = $"{account}/operations/{Guid.NewGuid()}";
        await AssertErrorAsync(await client.PutAsJsonAsync($"{operation}/reserve", new { currency = "RUB", amount = 1m }),
            HttpStatusCode.Conflict, "insufficient_funds");
        await AssertErrorAsync(await client.PutAsJsonAsync($"{operation}/credit", new { currency = "RUB", amount = 0.001m }),
            HttpStatusCode.BadRequest, "invalid_request");
        await AssertErrorAsync(await client.PutAsync($"{operation}/debit", null),
            HttpStatusCode.Conflict, "reservation_not_found");
        var balance = await ReadAsync(await client.GetAsync(account));
        Assert.Equal(0m, balance.GetProperty("balance").GetDecimal());
    }

    private HttpClient AuthorizedClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Wallet-Service-Key", _key);
        return client;
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task AssertErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }
}
