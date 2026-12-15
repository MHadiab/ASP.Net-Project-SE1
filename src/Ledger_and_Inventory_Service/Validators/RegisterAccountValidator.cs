using FluentValidation;
using Ledger_and_Inventory_Service.DTOs;

namespace Ledger_and_Inventory_Service.Validators;

public class RegisterAccountValidator : AbstractValidator<RegisterAccountRequest>
{
    public RegisterAccountValidator()
    {
        RuleFor(x => x.AccountId)
            .NotEmpty().WithMessage("account_id is required.");
    }
}

public class AccountStatusValidator : AbstractValidator<AccountStatusRequest>
{
    public AccountStatusValidator()
    {
        RuleFor(x => x.Active)
            .NotNull().WithMessage("active is required.");
    }
}