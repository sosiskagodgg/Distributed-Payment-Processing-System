using Wallet.Domain.Accounts;
using Wallet.Infrastructure.Persistence;

namespace Wallet.Api;

public static class WalletEndpoints
{
    public static void MapWalletEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var accounts = endpoints.MapGroup("/accounts");
        accounts.AddEndpointFilter(async (context, next) =>
        {
            try
            {
                if (context.Arguments.OfType<Guid>().Any(id => id == Guid.Empty))
                    return Error(400, "invalid_request", "Идентификатор не может быть пустым.");
                return await next(context);
            }
            catch (WalletOperationException ex)
            {
                return Error(409, ex.Code, ex.Message);
            }
            catch (ArgumentException ex)
            {
                return Error(400, "invalid_request", ex.Message);
            }
            catch (KeyNotFoundException)
            {
                return Error(404, "account_not_found", "Счёт не найден.");
            }
        });

        accounts.MapPut("/{accountId:guid}", async (Guid accountId, CreateAccountRequest request,
            PostgresWalletStore store, CancellationToken ct) =>
        {
            await store.CreateAccountAsync(accountId, request.Currency, ct);
            return Results.Ok(await store.GetBalanceAsync(accountId, ct));
        });

        accounts.MapGet("/{accountId:guid}", async (Guid accountId, PostgresWalletStore store, CancellationToken ct) =>
        {
            var balance = await store.GetBalanceAsync(accountId, ct);
            return balance is null ? Error(404, "account_not_found", "Счёт не найден.") : Results.Ok(balance);
        });

        accounts.MapPut("/{accountId:guid}/operations/{operationId:guid}/reserve",
            async (Guid accountId, Guid operationId, PaymentRequest request, PostgresWalletStore store, CancellationToken ct) =>
                Results.Ok(await store.ReserveAsync(accountId, operationId, request.Amount, request.Currency, ct)));

        accounts.MapPut("/{accountId:guid}/operations/{operationId:guid}/debit",
            async (Guid accountId, Guid operationId, PostgresWalletStore store, CancellationToken ct) =>
                Results.Ok(await store.DebitAsync(accountId, operationId, ct)));

        accounts.MapPut("/{accountId:guid}/operations/{operationId:guid}/release",
            async (Guid accountId, Guid operationId, PostgresWalletStore store, CancellationToken ct) =>
                Results.Ok(await store.ReleaseAsync(accountId, operationId, ct)));

        accounts.MapPut("/{accountId:guid}/operations/{operationId:guid}/compensate",
            async (Guid accountId, Guid operationId, CompensationRequest request, PostgresWalletStore store, CancellationToken ct) =>
                Results.Ok(await store.CompensateAsync(accountId, request.RecipientAccountId, operationId,
                    request.Amount, request.Currency, ct)));

        accounts.MapPut("/{accountId:guid}/operations/{operationId:guid}/credit",
            async (Guid accountId, Guid operationId, PaymentRequest request, PostgresWalletStore store, CancellationToken ct) =>
                Results.Ok(await store.CreditAsync(accountId, operationId, request.Amount, request.Currency, ct)));
    }

    private static IResult Error(int status, string code, string message) =>
        Results.Problem(statusCode: status, title: message, extensions: new Dictionary<string, object?> { ["code"] = code });

    public sealed record CreateAccountRequest(string Currency);
    public sealed record PaymentRequest(decimal Amount, string Currency);
    public sealed record CompensationRequest(Guid RecipientAccountId, decimal Amount, string Currency);
}
