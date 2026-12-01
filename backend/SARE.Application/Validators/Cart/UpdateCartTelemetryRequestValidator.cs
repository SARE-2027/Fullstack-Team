using FluentValidation;
using SARE.Application.DTOs.Cart;

namespace SARE.Application.Validators.Cart;

public class UpdateCartTelemetryRequestValidator : AbstractValidator<UpdateCartTelemetryRequest>
{
    public UpdateCartTelemetryRequestValidator()
    {
        RuleFor(x => x.BatteryPct)
            .InclusiveBetween((short)0, (short)100)
            .WithMessage("Battery percentage must be between 0 and 100.")
            .When(x => x.BatteryPct.HasValue);

        RuleFor(x => x.SwVersion)
            .MaximumLength(32)
            .WithMessage("Software version must not exceed 32 characters.")
            .When(x => x.SwVersion is not null);

        RuleFor(x => x.Status)
            .IsInEnum()
            .WithMessage("Invalid cart status.")
            .When(x => x.Status.HasValue);
    }
}
