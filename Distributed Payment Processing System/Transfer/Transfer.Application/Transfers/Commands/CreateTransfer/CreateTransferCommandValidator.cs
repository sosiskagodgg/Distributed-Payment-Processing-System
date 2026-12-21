using FluentValidation;
using Transfer.Domain.Transfers;
namespace Transfer.Application.Transfers.Commands.CreateTransfer;

public class CreateTransferCommandValidator : AbstractValidator<CreateTransferCommand>
{
    public CreateTransferCommandValidator()
    {
        RuleFor(x => x.SenderAccountId).NotEmpty().WithMessage("Аккаунт отправителя не может быть пустым.");
        
        RuleFor(x => x.RecipientAccountId)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .WithMessage("Аккаунт получателя не может быть пустым.")
            .NotEqual(x => x.SenderAccountId)
            .WithMessage("Аккаунты не могут совпадать.");
       
        RuleFor(x=>x.IdempotencyKey).NotEmpty().WithMessage("Ключ идемпотентности не может быть пустым.");
       
        RuleFor(x => x.Amount)
            .Cascade(CascadeMode.Stop)
            .GreaterThan(0).WithMessage("Сумма перевода должна быть положительной.")
            .Must(Money.IsSupportedAmount)
            .WithMessage("Сумма перевода должна укладываться в 16 цифр до запятой и 2 после неё.");
        
        RuleFor(x => x.Currency)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .Length(3)
            .Matches("^[A-Za-z]{3}$").WithMessage("Неккоректный формат валюты");


    }
}
