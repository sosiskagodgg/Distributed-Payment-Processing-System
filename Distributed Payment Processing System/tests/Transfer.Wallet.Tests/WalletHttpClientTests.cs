using System.Net;
using System.Net.Http.Json;
using Transfer.Application.Abstractions.Wallet;
using Transfer.Domain.Transfers;
using Transfer.Infrastructure.Wallet;

namespace Transfer.Wallet.Tests;

public sealed class WalletHttpClientTests
{
    private readonly AccountId _account = new(Guid.NewGuid());
    private readonly TransferId _transfer = TransferId.New();

    [Theory]
    [InlineData("Reserved", WalletOperationState.Reserved)]
    [InlineData("Debited", WalletOperationState.Debited)]
    [InlineData("Released", WalletOperationState.Released)]
    public async Task ReserveReturnsActualPersistedOperationState(string status, WalletOperationState expected)
    {
        using var http = CreateClient(async request =>
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal($"/accounts/{_account.Value:D}/operations/{_transfer.Value:D}/reserve", request.RequestUri!.AbsolutePath);
            var body = await request.Content!.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            Assert.Equal(30m, body.GetProperty("amount").GetDecimal());
            Assert.Equal("RUB", body.GetProperty("currency").GetString());
            return Operation(status);
        });
        var response = await new WalletHttpClient(http).ReserveAsync(_account, _transfer, new Money(30m, "rub"));
        Assert.Equal(expected, response.Status);
    }

    [Fact]
    public async Task RecognizedBusinessRejectionIsSeparateFromUnknownOutcome()
    {
        using var http = CreateClient(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = JsonContent.Create(new { code = "insufficient_funds" })
        }));
        var error = await Assert.ThrowsAsync<WalletRejectedException>(() =>
            new WalletHttpClient(http).ReserveAsync(_account, _transfer, new Money(30m, "RUB")));
        Assert.Equal("insufficient_funds", error.Code);
    }

    [Theory]
    [InlineData(503)]
    [InlineData(401)]
    [InlineData(409)]
    public async Task UnrecognizedHttpErrorDoesNotProveThatCommandFailed(int status)
    {
        using var http = CreateClient(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = JsonContent.Create(new { code = "unexpected" })
        }));
        await Assert.ThrowsAsync<WalletOutcomeUnknownException>(() => new WalletHttpClient(http).DebitAsync(_account, _transfer));
    }

    [Fact]
    public async Task UnexpectedSuccessfulResponseLeavesOutcomeUnknown()
    {
        using var http = CreateClient(_ => Task.FromResult(Operation("Released")));
        await Assert.ThrowsAsync<WalletOutcomeUnknownException>(() => new WalletHttpClient(http).DebitAsync(_account, _transfer));
    }

    [Fact]
    public async Task NetworkFailureAndTimeoutAreUnknownOutcomes()
    {
        using var network = CreateClient(_ => throw new HttpRequestException("No response"));
        using var timeout = CreateClient(_ => throw new OperationCanceledException());
        await Assert.ThrowsAsync<WalletOutcomeUnknownException>(() => new WalletHttpClient(network).DebitAsync(_account, _transfer));
        await Assert.ThrowsAsync<WalletOutcomeUnknownException>(() => new WalletHttpClient(timeout).DebitAsync(_account, _transfer));
    }

    private HttpResponseMessage Operation(string status) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new { operationId = _transfer.Value, amount = 30m, status })
    };

    private static HttpClient CreateClient(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) =>
        new(new Handler(send)) { BaseAddress = new Uri("http://localhost:5082/") };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
