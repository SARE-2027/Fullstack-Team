using System.Text.Json;
using Microsoft.Extensions.Options;
using SARE.Application.Common;
using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Domain.Enums;

namespace SARE.Infrastructure.Payments;

public sealed class MockPaymentHandler(IOptions<PaymentOptions> options) : IPaymentMethodHandler
{
    public string ProviderKey => "mock";

    public bool IsAvailable => options.Value.EnableMockProvider;

    public PaymentProviderCapabilities Capabilities { get; } = new(
        IsAsynchronous: true,
        SupportsWebhook: false,
        SupportsTransferProof: false,
        SupportsManualConfirmation: false,
        SupportsWalletTopUp: true,
        SupportsRefund: false);

    public Task<PaymentInitiationOutcome> InitiateAsync(PaymentInitiationContext context, CancellationToken ct = default)
    {
        if (!IsAvailable)
            throw new ConflictException("Mock payment provider is disabled.", "PAYMENT_METHOD_UNAVAILABLE");

        var mode = PaymentHandlerHelpers.ReadStringSetting(context.Method.SettingsJson, "mode") ?? "instant";
        if (string.Equals(mode, "async", StringComparison.OrdinalIgnoreCase))
        {
            var referenceCode = PaymentHandlerHelpers.GenerateReferenceCode("MOCK");
            var metadata = JsonSerializer.Serialize(new
            {
                mode = "async",
                referenceCode,
                completeEndpoint = $"/api/v1/payments/mock/{context.Transaction.Id}/complete",
                failEndpoint = $"/api/v1/payments/mock/{context.Transaction.Id}/fail"
            });

            return Task.FromResult(new PaymentInitiationOutcome(
                ResultingStatus: PaymentStatus.Pending,
                ActionType: PaymentActionType.QrUrl,
                ActionPayload: $"sare://mock-pay/{context.Transaction.Id}",
                ReferenceCode: referenceCode,
                ProviderTransactionId: $"mock_{context.Transaction.Id:N}",
                MetadataJson: metadata));
        }

        return Task.FromResult(new PaymentInitiationOutcome(
            ResultingStatus: PaymentStatus.Succeeded,
            ActionType: PaymentActionType.None,
            ActionPayload: null,
            ProviderTransactionId: $"mock_{context.Transaction.Id:N}",
            VerificationSource: PaymentVerificationSource.MockSimulation));
    }
}
