using SARE.Domain.Enums;
using SARE.Domain.Payments;

namespace SARE.Application.Common.Interfaces.Payments;

public sealed record PaymentProviderCapabilities(
    bool IsAsynchronous,
    bool SupportsWebhook,
    bool SupportsTransferProof,
    bool SupportsManualConfirmation,
    bool SupportsWalletTopUp,
    bool SupportsRefund);

public sealed record PaymentInitiationContext(
    PaymentTransaction Transaction,
    PaymentMethod Method,
    string Currency,
    DateTime UtcNow,
    string? ReturnUrl = null);

public sealed record PaymentInitiationOutcome(
    PaymentStatus ResultingStatus,
    PaymentActionType ActionType,
    string? ActionPayload,
    string? ReferenceCode = null,
    string? ProviderTransactionId = null,
    string? MetadataJson = null,
    PaymentVerificationSource VerificationSource = PaymentVerificationSource.None,
    string? FailureCode = null,
    string? FailureReason = null,
    bool RequiresWalletDebit = false);

public sealed record PaymentConfirmationContext(
    PaymentTransaction Transaction,
    PaymentMethod Method,
    Guid? StaffUserId,
    PaymentVerificationSource VerificationSource,
    string? Notes,
    DateTime UtcNow);

public sealed record PaymentConfirmationOutcome(
    bool Succeeded,
    string? ProviderTransactionId = null,
    string? FailureCode = null,
    string? FailureReason = null);

public sealed record PaymentCancellationContext(
    PaymentTransaction Transaction,
    PaymentMethod Method,
    string Reason,
    DateTime UtcNow);

public sealed record PaymentCancellationOutcome(
    bool Succeeded,
    string? FailureReason = null);

public sealed record PaymentWebhookContext(
    string ProviderKey,
    string RawBody,
    IReadOnlyDictionary<string, string> Headers,
    DateTime UtcNow);

public sealed record PaymentWebhookParseResult(
    bool SignatureValid,
    string ExternalEventId,
    string EventType,
    Guid? TransactionId = null,
    string? ProviderTransactionId = null,
    string? ReferenceCode = null,
    PaymentStatus? TargetStatus = null,
    string? FailureCode = null,
    string? FailureReason = null);

public sealed record PaymentRefundContext(
    PaymentTransaction Transaction,
    PaymentMethod Method,
    int AmountMinor,
    string Reason,
    Guid AdminUserId,
    DateTime UtcNow);

public sealed record PaymentRefundOutcome(
    bool Succeeded,
    string? ProviderRefundId = null,
    string? FailureCode = null,
    string? FailureReason = null);

/// <summary>
/// Pluggable contract for payment providers. Adding a new payment gateway/method requires implementing
/// this interface, registering it in DI, and configuring a row in payment_methods.
/// </summary>
public interface IPaymentMethodHandler
{
    string ProviderKey { get; }
    PaymentProviderCapabilities Capabilities { get; }
    bool IsAvailable => true;

    Task<PaymentInitiationOutcome> InitiateAsync(PaymentInitiationContext context, CancellationToken ct = default);

    Task<PaymentConfirmationOutcome> ConfirmAsync(PaymentConfirmationContext context, CancellationToken ct = default) =>
        Task.FromResult(new PaymentConfirmationOutcome(true, context.Transaction.ProviderTransactionId));

    Task<PaymentCancellationOutcome> CancelAsync(PaymentCancellationContext context, CancellationToken ct = default) =>
        Task.FromResult(new PaymentCancellationOutcome(true));

    Task<PaymentWebhookParseResult> ParseWebhookAsync(PaymentWebhookContext context, CancellationToken ct = default) =>
        Task.FromResult(new PaymentWebhookParseResult(
            SignatureValid: false,
            ExternalEventId: string.Empty,
            EventType: "unsupported",
            FailureCode: "WEBHOOK_NOT_SUPPORTED",
            FailureReason: $"Provider '{ProviderKey}' does not accept direct webhooks."));

    Task<PaymentRefundOutcome> RefundAsync(PaymentRefundContext context, CancellationToken ct = default) =>
        Task.FromResult(new PaymentRefundOutcome(
            Succeeded: false,
            FailureCode: "REFUND_NOT_SUPPORTED",
            FailureReason: $"Provider '{ProviderKey}' does not support refunds yet."));
}
