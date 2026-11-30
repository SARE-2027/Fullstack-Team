using System.Text.Json;
using FluentValidation;
using SARE.Application.DTOs.Payments;

namespace SARE.Application.Validators.Payments;

public sealed class InitiatePaymentRequestValidator : AbstractValidator<InitiatePaymentRequest>
{
    public InitiatePaymentRequestValidator()
    {
        RuleFor(x => x.PaymentMethodCode)
            .NotEmpty().MaximumLength(64)
            .Matches("^[a-z0-9_\\-]+$").WithMessage("PaymentMethodCode must contain lowercase letters, digits, hyphens, or underscores.");

        RuleFor(x => x.IdempotencyKey)
            .MaximumLength(128)
            .When(x => !string.IsNullOrWhiteSpace(x.IdempotencyKey));

        RuleFor(x => x.ReturnUrl)
            .MaximumLength(500)
            .When(x => !string.IsNullOrWhiteSpace(x.ReturnUrl));
    }
}

public sealed class SubmitTransferProofRequestValidator : AbstractValidator<SubmitTransferProofRequest>
{
    public SubmitTransferProofRequestValidator()
    {
        RuleFor(x => x.SenderIdentifier).MaximumLength(100).When(x => x.SenderIdentifier is not null);
        RuleFor(x => x.SenderReference).MaximumLength(100).When(x => x.SenderReference is not null);
    }
}

public sealed class WalletTopUpRequestValidator : AbstractValidator<WalletTopUpRequest>
{
    public WalletTopUpRequestValidator()
    {
        RuleFor(x => x.PaymentMethodCode).NotEmpty().MaximumLength(64);
        RuleFor(x => x.AmountMinor).GreaterThan(0).LessThanOrEqualTo(50_000_000);
        RuleFor(x => x.IdempotencyKey).MaximumLength(128).When(x => !string.IsNullOrWhiteSpace(x.IdempotencyKey));
    }
}

public sealed class AdminWalletTopUpRequestValidator : AbstractValidator<AdminWalletTopUpRequest>
{
    public AdminWalletTopUpRequestValidator()
    {
        RuleFor(x => x.AmountMinor).GreaterThan(0).LessThanOrEqualTo(50_000_000);
        RuleFor(x => x.IdempotencyKey).NotEmpty().MaximumLength(128);
        RuleFor(x => x.Notes).MaximumLength(300).When(x => x.Notes is not null);
    }
}

public sealed class TransferInboxRequestValidator : AbstractValidator<TransferInboxRequest>
{
    public TransferInboxRequestValidator()
    {
        RuleFor(x => x.ProviderKey).NotEmpty().MaximumLength(64);
        RuleFor(x => x.RawMessage).NotEmpty().MaximumLength(2000);
        RuleFor(x => x.ExternalEventId).MaximumLength(128).When(x => x.ExternalEventId is not null);
    }
}

public sealed class CreatePaymentMethodRequestValidator : AbstractValidator<CreatePaymentMethodRequest>
{
    public CreatePaymentMethodRequestValidator()
    {
        RuleFor(x => x.Code)
            .NotEmpty().MaximumLength(64)
            .Matches("^[a-z0-9_\\-]+$").WithMessage("Code must be lowercase alphanumeric with hyphens or underscores.");
        RuleFor(x => x.ProviderKey).NotEmpty().MaximumLength(64);
        RuleFor(x => x.NameAr).NotEmpty().MaximumLength(100);
        RuleFor(x => x.NameEn).NotEmpty().MaximumLength(100);
        RuleFor(x => x.DescriptionAr).MaximumLength(300).When(x => x.DescriptionAr is not null);
        RuleFor(x => x.DescriptionEn).MaximumLength(300).When(x => x.DescriptionEn is not null);
        RuleFor(x => x.IconKey).MaximumLength(64).When(x => x.IconKey is not null);
        RuleFor(x => x.MinAmountMinor).GreaterThanOrEqualTo(0).When(x => x.MinAmountMinor.HasValue);
        RuleFor(x => x.MaxAmountMinor).GreaterThan(0).When(x => x.MaxAmountMinor.HasValue);
        RuleFor(x => x).Must(x => !x.MinAmountMinor.HasValue || !x.MaxAmountMinor.HasValue || x.MinAmountMinor <= x.MaxAmountMinor)
            .WithMessage("MinAmountMinor cannot exceed MaxAmountMinor.");
        RuleFor(x => x.ExpiresInSeconds).InclusiveBetween(30, 86400);
        RuleFor(x => x.SettingsJson).Must(BeValidJsonObjectOrEmpty).WithMessage("SettingsJson must be a valid JSON object.");
    }

    internal static bool BeValidJsonObjectOrEmpty(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return true;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

public sealed class UpdatePaymentMethodRequestValidator : AbstractValidator<UpdatePaymentMethodRequest>
{
    public UpdatePaymentMethodRequestValidator()
    {
        RuleFor(x => x.NameAr).NotEmpty().MaximumLength(100);
        RuleFor(x => x.NameEn).NotEmpty().MaximumLength(100);
        RuleFor(x => x.DescriptionAr).MaximumLength(300).When(x => x.DescriptionAr is not null);
        RuleFor(x => x.DescriptionEn).MaximumLength(300).When(x => x.DescriptionEn is not null);
        RuleFor(x => x.IconKey).MaximumLength(64).When(x => x.IconKey is not null);
        RuleFor(x => x.MinAmountMinor).GreaterThanOrEqualTo(0).When(x => x.MinAmountMinor.HasValue);
        RuleFor(x => x.MaxAmountMinor).GreaterThan(0).When(x => x.MaxAmountMinor.HasValue);
        RuleFor(x => x).Must(x => !x.MinAmountMinor.HasValue || !x.MaxAmountMinor.HasValue || x.MinAmountMinor <= x.MaxAmountMinor)
            .WithMessage("MinAmountMinor cannot exceed MaxAmountMinor.");
        RuleFor(x => x.ExpiresInSeconds).InclusiveBetween(30, 86400);
        RuleFor(x => x.SettingsJson).Must(CreatePaymentMethodRequestValidator.BeValidJsonObjectOrEmpty)
            .WithMessage("SettingsJson must be a valid JSON object.");
    }
}

public sealed class ResolveReviewPaymentRequestValidator : AbstractValidator<ResolveReviewPaymentRequest>
{
    public ResolveReviewPaymentRequestValidator()
    {
        RuleFor(x => x.Notes).NotEmpty().MaximumLength(500);
    }
}
