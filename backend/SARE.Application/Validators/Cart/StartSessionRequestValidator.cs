using FluentValidation;
using SARE.Application.DTOs.Cart;

namespace SARE.Application.Validators.Cart;

public class StartSessionRequestValidator : AbstractValidator<StartSessionRequest>
{
    public StartSessionRequestValidator()
    {
        RuleFor(x => x.UserId).NotEqual(Guid.Empty).When(x => x.UserId.HasValue);
        RuleFor(x => x).Must(x => !x.UserId.HasValue || string.IsNullOrWhiteSpace(x.NfcUid))
            .WithMessage("Choose UserId or NfcUid, not both.").OverridePropertyName("UserId");
        RuleFor(x => x.CartId)
            .NotEmpty().WithMessage("CartId is required.")
            .MaximumLength(32).WithMessage("CartId must not exceed 32 characters.");

        RuleFor(x => x.NfcUid)
            .MaximumLength(64).WithMessage("NfcUid must not exceed 64 characters.")
            .When(x => !string.IsNullOrEmpty(x.NfcUid));
    }
}
