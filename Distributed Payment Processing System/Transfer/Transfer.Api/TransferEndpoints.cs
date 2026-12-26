using FluentValidation;
using MediatR;
using Transfer.Application.Common;
using Transfer.Application.Transfers.Commands.CreateTransfer;
using Transfer.Application.Transfers.Queries.GetTransferById;

namespace Transfer.Api;

public static class TransferEndpoints
{
    public static IEndpointRouteBuilder MapTransferEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var transfers = endpoints.MapGroup("/transfers").RequireAuthorization();
        transfers.AddEndpointFilter(async (context, next) =>
        {
            try
            {
                return await next(context);
            }
            catch (ValidationException ex)
            {
                return Results.ValidationProblem(ex.Errors
                    .GroupBy(error => error.PropertyName)
                    .ToDictionary(group => group.Key, group => group.Select(error => error.ErrorMessage).ToArray()));
            }
        });

        transfers.MapPost("", async (CreateTransferCommand command, ISender sender, CancellationToken cancellationToken) =>
        {
            var result = await sender.Send(command, cancellationToken);
            if (!result.IsSuccess)
                return Error(result.ErrorType, result.Error);

            var id = result.Value.Value;
            return Results.Created($"/transfers/{id}", new { Id = id });
        });

        transfers.MapGet("/{id:guid}", async (Guid id, ISender sender, CancellationToken cancellationToken) =>
        {
            var result = await sender.Send(new GetTransferByIdQuery(id), cancellationToken);
            return result.IsSuccess ? Results.Ok(result.Value) : Error(result.ErrorType, result.Error);
        });

        return endpoints;
    }

    private static IResult Error(ErrorType? type, string? message) => type switch
    {
        ErrorType.Validation => Results.BadRequest(new { error = message }),
        ErrorType.Conflict => Results.Conflict(new { error = message }),
        ErrorType.Unauthorized => Results.Unauthorized(),
        ErrorType.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
        ErrorType.NotFound => Results.NotFound(new { error = message }),
        _ => Results.Problem()
    };
}
