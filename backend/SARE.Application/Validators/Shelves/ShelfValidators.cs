using FluentValidation;
using SARE.Application.DTOs.Shelves;
using SARE.Domain.Enums;

namespace SARE.Application.Validators.Shelves;

public sealed class CreateShelfRequestValidator : AbstractValidator<CreateShelfRequest>
{
    public CreateShelfRequestValidator()
    {
        RuleFor(x => x.VariantId).NotEqual(Guid.Empty).When(x => x.VariantId.HasValue);
        RuleFor(x => x.Label).MaximumLength(64);
        RuleFor(x => x.SwVersion).MaximumLength(32);
        RuleFor(x => x.LowStockThreshold).GreaterThanOrEqualTo(0).When(x => x.LowStockThreshold.HasValue);
    }
}

public sealed class AssignShelfVariantRequestValidator : AbstractValidator<AssignShelfVariantRequest>
{
    public AssignShelfVariantRequestValidator()
    {
        RuleFor(x => x.VariantId).NotEqual(Guid.Empty).When(x => x.VariantId.HasValue);
        RuleFor(x => x.Label).MaximumLength(64);
        RuleFor(x => x.LowStockThreshold).GreaterThanOrEqualTo(0).When(x => x.LowStockThreshold.HasValue);
    }
}

public sealed class UpdateShelfStatusRequestValidator : AbstractValidator<UpdateShelfStatusRequest>
{
    public UpdateShelfStatusRequestValidator() => RuleFor(x => x.Status).IsInEnum();
}

public sealed class UpdateShelfTelemetryRequestValidator : AbstractValidator<UpdateShelfTelemetryRequest>
{
    public UpdateShelfTelemetryRequestValidator()
    {
        RuleFor(x => x.CurrentWeightG).InclusiveBetween(0, 1_000_000).When(x => x.CurrentWeightG.HasValue);
        RuleFor(x => x.BatteryPct).InclusiveBetween((short)0, (short)100).When(x => x.BatteryPct.HasValue);
        RuleFor(x => x.SwVersion).MaximumLength(32);
        RuleFor(x => x.Status).Must(x => x is ShelfStatus.Active or ShelfStatus.Disabled)
            .WithMessage("Telemetry can only report Active or Disabled status.")
            .When(x => x.Status.HasValue);
    }
}

public sealed class ShelfQueryValidator : AbstractValidator<ShelfQuery>
{
    public ShelfQueryValidator()
    {
        RuleFor(x => x.Status).IsInEnum().When(x => x.Status.HasValue);
        RuleFor(x => x.Search).MaximumLength(150);
        RuleFor(x => x.Page).GreaterThanOrEqualTo(1);
        RuleFor(x => x.PageSize).InclusiveBetween(1, 200);
        RuleFor(x => x)
            .Must(x => (long)(x.Page - 1) * x.PageSize <= int.MaxValue)
            .When(x => x.Page >= 1 && x.PageSize is >= 1 and <= 200)
            .OverridePropertyName(nameof(ShelfQuery.Page))
            .WithMessage("The requested page is too large.");
    }
}

public sealed class ReportShelfMovementRequestValidator : AbstractValidator<ReportShelfMovementRequest>
{
    public ReportShelfMovementRequestValidator(TimeProvider time)
    {
        RuleFor(x => x.EventId).NotEmpty();
        RuleFor(x => x.Sequence).InclusiveBetween(1, int.MaxValue - 1);
        RuleFor(x => x.WeightBeforeG).InclusiveBetween(0, 1_000_000);
        RuleFor(x => x.WeightAfterG).InclusiveBetween(0, 1_000_000);
        RuleFor(x => x).Must(x => x.WeightAfterG != x.WeightBeforeG)
            .WithMessage("A shelf movement needs a weight change.").OverridePropertyName("WeightAfterG");
        RuleFor(x => x.IsStable).Equal(true)
            .WithMessage("Wait for a stable shelf weight before sending a movement.");
        RuleFor(x => x.OccurredAtUtc)
            .Must(x => x != default && x.Kind == DateTimeKind.Utc)
            .WithMessage("OccurredAtUtc must be a valid UTC timestamp.")
            .Must(x => x <= time.GetUtcNow().UtcDateTime.AddMinutes(1))
            .WithMessage("OccurredAtUtc cannot be in the future.");
    }
}
