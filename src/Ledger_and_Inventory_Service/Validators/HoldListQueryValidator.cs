using FluentValidation;
using Ledger_and_Inventory_Service.DTOs;

namespace Ledger_and_Inventory_Service.Validators;

public class HoldListQueryValidator : AbstractValidator<HoldListQuery>
{
    private static readonly string[] Statuses = ["ACTIVE", "CAPTURED", "RELEASED", "EXPIRED"];

    public HoldListQueryValidator()
    {
        RuleFor(x => x.Limit)
            .InclusiveBetween(1, 200).WithMessage("limit must be between 1 and 200.");

        RuleFor(x => x.AccountId)
            .NotEqual(Guid.Empty).When(x => x.AccountId is not null)
            .WithMessage("account_id must not be empty.");

        RuleFor(x => x.TransferId)
            .NotEqual(Guid.Empty).When(x => x.TransferId is not null)
            .WithMessage("transfer_id must not be empty.");

        // فقط نام‌ها (نه عددی مثل "1" که Enum.TryParse می‌پذیرد)
        RuleFor(x => x.Status)
            .Must(value => Statuses.Contains(value, StringComparer.OrdinalIgnoreCase))
            .When(x => x.Status is not null)
            .WithMessage("status must be ACTIVE, CAPTURED, RELEASED or EXPIRED.");

        RuleFor(x => x.Cursor)
            .MaximumLength(4096).WithMessage("cursor is invalid.");
    }
}
