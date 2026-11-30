using SARE.Application.Common.Interfaces.Payments;
using SARE.Domain.Enums;

namespace SARE.Infrastructure.Payments;

public sealed class WalletPaymentHandler : IPaymentMethodHandler
{
    public string ProviderKey => "wallet";

    public PaymentProviderCapabilities Capabilities { get; } = new(
        IsAsynchronous: false,
        SupportsWebhook: false,
        SupportsTransferProof: false,
        SupportsManualConfirmation: false,
        SupportsWalletTopUp: false,
        SupportsRefund: false);

    public Task<PaymentInitiationOutcome> InitiateAsync(PaymentInitiationContext context, CancellationToken ct = default)
    {
        return Task.FromResult(new PaymentInitiationOutcome(
            ResultingStatus: PaymentStatus.Succeeded,
            ActionType: PaymentActionType.None,
            ActionPayload: null,
            VerificationSource: PaymentVerificationSource.Instant,
            RequiresWalletDebit: true));
    }
}
