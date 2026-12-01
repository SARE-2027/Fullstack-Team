using FluentValidation;
using SARE.Application.DTOs.Cart;

namespace SARE.Application.Validators.Cart;

public sealed class UpdateCartStatusRequestValidator : AbstractValidator<UpdateCartStatusRequest>
{
    public UpdateCartStatusRequestValidator()
    {
        RuleFor(x => x.Status)
            .IsInEnum()
            .WithMessage("Cart status must be either Active or Disabled.");
    }
}

