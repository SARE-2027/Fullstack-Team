using System.Globalization;
using System.Text.Json;
using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Domain.Enums;

namespace SARE.Infrastructure.Payments;

public sealed class VodafoneCashPaymentHandler : IPaymentMethodHandler
{
    public string ProviderKey => "vodafone_cash";

    public PaymentProviderCapabilities Capabilities { get; } = new(
        IsAsynchronous: true,
        SupportsWebhook: true,
        SupportsTransferProof: true,
        SupportsManualConfirmation: true,
        SupportsWalletTopUp: true,
        SupportsRefund: false);

    public Task<PaymentInitiationOutcome> InitiateAsync(PaymentInitiationContext context, CancellationToken ct = default)
    {
        var merchantPhone = PaymentHandlerHelpers.ReadStringSetting(context.Method.SettingsJson, "merchantPhone");
        if (string.IsNullOrWhiteSpace(merchantPhone))
        {
            throw new ConflictException(
                "Vodafone Cash merchant wallet number ('merchantPhone') is not configured.",
                "PAYMENT_METHOD_NOT_CONFIGURED");
        }

        var merchantName = PaymentHandlerHelpers.ReadStringSetting(context.Method.SettingsJson, "merchantName") ?? "SARE Market";
        var referenceCode = PaymentHandlerHelpers.GenerateReferenceCode("SARE");
        var amountMinor = context.Transaction.AmountMinor;
        var amountMajor = amountMinor / 100m;
        var formattedAmount = amountMajor.ToString("0.##", CultureInfo.InvariantCulture);

        // Vodafone Cash USSD (*9*7*number*amount#) supports integer EGP amounts; fractional amounts use Ana Vodafone app.
        string? ussdCode = amountMinor % 100 == 0
            ? $"*9*7*{merchantPhone}*{amountMinor / 100}#"
            : null;
        string? ussdQrUri = ussdCode is not null
            ? $"tel:{Uri.EscapeDataString(ussdCode)}"
            : null;

        var metadata = JsonSerializer.Serialize(new
        {
            merchantPhone,
            merchantName,
            amountMajor,
            currency = context.Currency,
            referenceCode,
            ussdCode,
            ussdQrUri,
            instructionsAr = ussdCode is not null
                ? $"امسح الـ QR أو حوّل {formattedAmount} جنيه عبر فودافون كاش إلى {merchantPhone} باستخدام {ussdCode} ثم اضغط تم التحويل."
                : $"حوّل {formattedAmount} جنيه عبر تطبيق أنا فودافون (فودافون كاش) إلى {merchantPhone} ثم اضغط تم التحويل.",
            instructionsEn = ussdCode is not null
                ? $"Scan the QR or transfer {formattedAmount} {context.Currency} via Vodafone Cash to {merchantPhone} using {ussdCode}, then tap I Paid."
                : $"Transfer {formattedAmount} {context.Currency} via Ana Vodafone (Vodafone Cash) to {merchantPhone}, then tap I Paid."
        });

        return Task.FromResult(new PaymentInitiationOutcome(
            ResultingStatus: PaymentStatus.Pending,
            ActionType: PaymentActionType.TransferInstructions,
            ActionPayload: ussdQrUri ?? merchantPhone,
            ReferenceCode: referenceCode,
            MetadataJson: metadata));
    }
}
