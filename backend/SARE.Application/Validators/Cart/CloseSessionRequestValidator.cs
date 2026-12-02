using FluentValidation;
using SARE.Application.DTOs.Cart;
using SARE.Domain.Enums;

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
            .Must(reason => reason != CloseReason.Paid)
            .WithMessage("Manual session close cannot use the 'Paid' reason; complete a payment instead.")
            .When(x => x.Reason.HasValue);
    }
}
