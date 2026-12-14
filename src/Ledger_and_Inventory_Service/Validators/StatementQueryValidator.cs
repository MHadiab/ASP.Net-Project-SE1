using FluentValidation;
using Ledger_and_Inventory_Service.DTOs;
using Ledger_and_Inventory_Service.Services;

namespace Ledger_and_Inventory_Service.Validators;

public class StatementQueryValidator : AbstractValidator<StatementQuery>
{
    public StatementQueryValidator()
    {
        RuleFor(x => x.Limit)
            .InclusiveBetween(1, 200).WithMessage("limit must be between 1 and 200.");

        RuleFor(x => x.From)
            .Must(value => StatementRange.TryParse(value, false, out _))
            .When(x => x.From is not null)
            .WithMessage("from must be yyyy-MM-dd (Asia/Tehran) or an ISO 8601 UTC timestamp ending in Z.");

        RuleFor(x => x.To)
            .Must(value => StatementRange.TryParse(value, true, out _))
            .When(x => x.To is not null)
            .WithMessage("to must be yyyy-MM-dd (Asia/Tehran) or an ISO 8601 UTC timestamp ending in Z.");

        RuleFor(x => x.Cursor)
            .MaximumLength(4096).WithMessage("cursor is invalid.");
    }
}