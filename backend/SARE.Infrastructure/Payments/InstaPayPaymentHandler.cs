using System.Globalization;
using System.Text.Json;
using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Domain.Enums;

namespace SARE.Infrastructure.Payments;

public sealed class InstaPayPaymentHandler : IPaymentMethodHandler
{
    public string ProviderKey => "instapay";

    public PaymentProviderCapabilities Capabilities { get; } = new(
        IsAsynchronous: true,
        SupportsWebhook: true,
        SupportsTransferProof: true,
        SupportsManualConfirmation: true,
        SupportsWalletTopUp: true,
        SupportsRefund: false);

    public Task<PaymentInitiationOutcome> InitiateAsync(PaymentInitiationContext context, CancellationToken ct = default)
    {
        var ipa = PaymentHandlerHelpers.ReadStringSetting(context.Method.SettingsJson, "ipa");
        var paymentLink = PaymentHandlerHelpers.ReadStringSetting(context.Method.SettingsJson, "paymentLink");
        if (string.IsNullOrWhiteSpace(ipa) && string.IsNullOrWhiteSpace(paymentLink))
        {
            throw new ConflictException(
                "InstaPay merchant address ('ipa' or 'paymentLink') is not configured.",
                "PAYMENT_METHOD_NOT_CONFIGURED");
        }

        var merchantName = PaymentHandlerHelpers.ReadStringSetting(context.Method.SettingsJson, "merchantName") ?? "SARE Market";
        var referenceCode = PaymentHandlerHelpers.GenerateReferenceCode("SARE");
        var amountMajor = context.Transaction.AmountMinor / 100m;
        var formattedAmount = amountMajor.ToString("0.##", CultureInfo.InvariantCulture);

        var metadata = JsonSerializer.Serialize(new
        {
            ipa,
            paymentLink,
            merchantName,
            amountMajor,
            currency = context.Currency,
            referenceCode,
            instructionsAr = !string.IsNullOrWhiteSpace(ipa)
                ? $"حوّل {formattedAmount} جنيه عبر InstaPay إلى {ipa} واكتب الكود {referenceCode} في الملاحظات ثم اضغط تم التحويل."
                : $"امسح رمز الـ QR للتحويل بمبلغ {formattedAmount} جنيه عبر InstaPay واكتب الكود {referenceCode} في الملاحظات.",
            instructionsEn = !string.IsNullOrWhiteSpace(ipa)
                ? $"Transfer {formattedAmount} {context.Currency} via InstaPay to {ipa} with remark {referenceCode}, then tap I Paid."
                : $"Scan the QR to transfer {formattedAmount} {context.Currency} via InstaPay with remark {referenceCode}."
        });

        var hasLink = !string.IsNullOrWhiteSpace(paymentLink);
        return Task.FromResult(new PaymentInitiationOutcome(
            ResultingStatus: PaymentStatus.Pending,
            ActionType: hasLink ? PaymentActionType.QrUrl : PaymentActionType.TransferInstructions,
            ActionPayload: hasLink ? paymentLink : ipa,
            ReferenceCode: referenceCode,
            MetadataJson: metadata));
    }
}
