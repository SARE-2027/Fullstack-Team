using FluentValidation;
using SARE.Application.DTOs.Cart;

namespace SARE.Application.Validators.Cart;

public sealed class SessionQueryValidator : AbstractValidator<SessionQuery>
{
    public SessionQueryValidator()
    {
        RuleFor(query => query.Status)
            .IsInEnum()
            .When(query => query.Status.HasValue);

        RuleFor(query => query.BasketState)
            .IsInEnum()
            .When(query => query.BasketState.HasValue);

        RuleFor(query => query.CartId)
            .MaximumLength(32)
            .When(query => !string.IsNullOrWhiteSpace(query.CartId));

        RuleFor(query => query.Page)
            .GreaterThanOrEqualTo(1);

        RuleFor(query => query.PageSize)
            .InclusiveBetween(1, 100);

        RuleFor(query => query)
            .Must(query => (long)(query.Page - 1) * query.PageSize <= int.MaxValue)
            .When(query => query.Page >= 1 && query.PageSize is >= 1 and <= 100)
            .OverridePropertyName(nameof(SessionQuery.Page))
            .WithMessage("The requested page is too large.");
    }
}
