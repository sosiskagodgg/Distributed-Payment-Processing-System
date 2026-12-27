using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Transfer.Application.Abstractions.Wallet;
using Transfer.Domain.Transfers;

namespace Transfer.Infrastructure.Wallet;

public sealed class WalletHttpClient(HttpClient client) : IWalletClient
{
    public Task<WalletOperationResult> ReserveAsync(AccountId accountId, TransferId operationId, Money amount, CancellationToken cancellationToken = default) =>
        SendAsync(accountId, operationId, "reserve", amount, cancellationToken);

    public Task<WalletOperationResult> DebitAsync(AccountId accountId, TransferId operationId, CancellationToken cancellationToken = default) =>
        SendAsync(accountId, operationId, "debit", null, cancellationToken);

    public Task<WalletOperationResult> ReleaseAsync(AccountId accountId, TransferId operationId, CancellationToken cancellationToken = default) =>
        SendAsync(accountId, operationId, "release", null, cancellationToken);

    public Task<WalletOperationResult> CreditAsync(AccountId accountId, TransferId operationId, Money amount, CancellationToken cancellationToken = default) =>
        SendAsync(accountId, operationId, "credit", amount, cancellationToken);

    public Task<WalletOperationResult> CompensateAsync(AccountId senderId, AccountId recipientId, TransferId operationId,
        Money amount, CancellationToken cancellationToken = default) =>
        SendAsync(senderId, operationId, "compensate", amount, cancellationToken, recipientId);

    private async Task<WalletOperationResult> SendAsync(AccountId accountId, TransferId operationId,
        string action, Money? amount, CancellationToken cancellationToken, AccountId? recipientId = null)
    {
        if (accountId.Value == Guid.Empty || operationId.Value == Guid.Empty)
            throw new ArgumentException("Wallet account and operation IDs must not be empty.");

        using var request = new HttpRequestMessage(HttpMethod.Put,
            $"accounts/{accountId.Value:D}/operations/{operationId.Value:D}/{action}");
        if (amount is not null)
            request.Content = recipientId is { } recipient
                ? JsonContent.Create(new { recipientAccountId = recipient.Value, amount = amount.Amount, currency = amount.Currency })
                : JsonContent.Create(new { amount = amount.Amount, currency = amount.Currency });

        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Conflict)
                {
                    var error = await response.Content.ReadFromJsonAsync<ErrorResponse>(cancellationToken);
                    if (error?.Code is { } code && IsKnownRejection(response.StatusCode, code))
                        throw new WalletRejectedException(code);
                }
                throw new WalletOutcomeUnknownException($"Wallet returned HTTP {(int)response.StatusCode}.");
            }

            var data = await response.Content.ReadFromJsonAsync<OperationResponse>(cancellationToken);
            if (data is null || data.OperationId != operationId.Value || !Money.IsSupportedAmount(data.Amount)
                || (amount is not null && data.Amount != amount.Amount)
                || !Enum.TryParse<WalletOperationState>(data.Status, out var status)
                || status.ToString() != data.Status || !MatchesAction(action, status))
            {
                throw new WalletOutcomeUnknownException("Wallet returned an unexpected operation.");
            }

            return new WalletOperationResult(data.OperationId, data.Amount, status);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new WalletOutcomeUnknownException("Wallet request timed out.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new WalletOutcomeUnknownException("Wallet response was not received.", ex);
        }
        catch (IOException ex)
        {
            throw new WalletOutcomeUnknownException("Wallet response could not be read.", ex);
        }
        catch (JsonException ex)
        {
            throw new WalletOutcomeUnknownException("Wallet returned an invalid response.", ex);
        }
    }

    private static bool IsKnownRejection(HttpStatusCode status, string code) => status switch
    {
        HttpStatusCode.BadRequest => code == "invalid_request",
        HttpStatusCode.NotFound => code == "account_not_found",
        HttpStatusCode.Conflict => code is "insufficient_funds" or "balance_limit"
            or "reservation_not_found" or "invalid_operation_state" or "operation_conflict" or "credit_cancelled",
        _ => false
    };

    private static bool MatchesAction(string action, WalletOperationState status) => action switch
    {
        "reserve" => status is WalletOperationState.Reserved or WalletOperationState.Debited or WalletOperationState.Released or WalletOperationState.Refunded,
        "debit" => status == WalletOperationState.Debited,
        "release" => status == WalletOperationState.Released,
        "credit" => status == WalletOperationState.Credited,
        "compensate" => status is WalletOperationState.Credited or WalletOperationState.Refunded,
        _ => false
    };

    private sealed record OperationResponse(Guid OperationId, decimal Amount, string Status);
    private sealed record ErrorResponse(string? Code);
}
