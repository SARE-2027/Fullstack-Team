using FluentValidation;
using SARE.Application.DTOs.Cart;

namespace SARE.Application.Validators.Cart;

public class CloseSessionRequestValidator : AbstractValidator<CloseSessionRequest>
{
    public CloseSessionRequestValidator()
    {
        RuleFor(x => x.ClosedByUserId)
            .Must(id => id != Guid.Empty).WithMessage("ClosedByUserId cannot be empty when provided.")
            .When(x => x.ClosedByUserId.HasValue);

        RuleFor(x => x.Reason)
            .IsInEnum().WithMessage("Invalid session close reason.")
            .When(x => x.Reason.HasValue);
    }
}
