using System.Text.Json;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Domain.Enums;

namespace SARE.Infrastructure.Payments;

public sealed class CashierPaymentHandler : IPaymentMethodHandler
{
    public string ProviderKey => "cashier";

    public PaymentProviderCapabilities Capabilities { get; } = new(
        IsAsynchronous: true,
        SupportsWebhook: false,
        SupportsTransferProof: false,
        SupportsManualConfirmation: true,
        SupportsWalletTopUp: true,
        SupportsRefund: false);

    public Task<PaymentInitiationOutcome> InitiateAsync(PaymentInitiationContext context, CancellationToken ct = default)
    {
        var channel = PaymentHandlerHelpers.ReadStringSetting(context.Method.SettingsJson, "channel")
            ?? (context.Method.Code.Contains("pos", StringComparison.OrdinalIgnoreCase) ? "pos" : "cash");
        var referenceCode = PaymentHandlerHelpers.GenerateReferenceCode("SARE");
        var amountMajor = context.Transaction.AmountMinor / 100m;

        var metadata = JsonSerializer.Serialize(new
        {
            channel,
            referenceCode,
            amountMajor,
            currency = context.Currency,
            instructionsAr = channel == "pos"
                ? $"توجّه إلى الكاشير للدفع بالبطاقة (POS) وقدّم الكود {referenceCode}."
                : $"توجّه إلى الكاشير للدفع نقدًا وقدّم الكود {referenceCode}.",
            instructionsEn = channel == "pos"
                ? $"Proceed to the cashier to pay by card (POS) with code {referenceCode}."
                : $"Proceed to the cashier to pay in cash with code {referenceCode}."
        });

        return Task.FromResult(new PaymentInitiationOutcome(
            ResultingStatus: PaymentStatus.Pending,
            ActionType: PaymentActionType.CashierCode,
            ActionPayload: $"sare://cashier/{referenceCode}",
            ReferenceCode: referenceCode,
            MetadataJson: metadata));
    }
}
