using System.Text.Json;
using SARE.Application.DTOs.Cart;
using SARE.Domain.Enums;

namespace SARE.Application.DTOs.Payments;

public sealed record PaymentMethodResponse(
    string Code,
    string ProviderKey,
    string NameAr,
    string NameEn,
    string? DescriptionAr,
    string? DescriptionEn,
    string? IconKey,
    int SortOrder,
    bool RequiresAuthenticatedUser,
    bool SupportsKiosk,
    bool SupportsMobile,
    bool SupportsWalletTopUp,
    bool SupportsTransferProof,
    bool IsAsynchronous,
    int? MinAmountMinor,
    int? MaxAmountMinor,
    int ExpiresInSeconds,
    bool IsEligibleForCurrentContext = true,
    string? IneligibleReason = null);

public sealed record AvailablePaymentMethodsResponse(
    string Currency,
    long? WalletBalanceMinor,
    IReadOnlyList<PaymentMethodResponse> Methods);

public sealed record PaymentMethodAdminResponse(
    string Code,
    string ProviderKey,
    string NameAr,
    string NameEn,
    string? DescriptionAr,
    string? DescriptionEn,
    string? IconKey,
    bool IsEnabled,
    int SortOrder,
    bool RequiresAuthenticatedUser,
    bool SupportsKiosk,
    bool SupportsMobile,
    bool SupportsWalletTopUp,
    int? MinAmountMinor,
    int? MaxAmountMinor,
    int ExpiresInSeconds,
    string? SettingsJson,
    bool HandlerRegistered,
    bool HandlerAvailable,
    DateTime UpdatedAtUtc);

public sealed record CreatePaymentMethodRequest(
    string Code,
    string ProviderKey,
    string NameAr,
    string NameEn,
    string? DescriptionAr = null,
    string? DescriptionEn = null,
    string? IconKey = null,
    bool IsEnabled = true,
    int SortOrder = 100,
    bool RequiresAuthenticatedUser = false,
    bool SupportsKiosk = true,
    bool SupportsMobile = true,
    bool SupportsWalletTopUp = false,
    int? MinAmountMinor = null,
    int? MaxAmountMinor = null,
    int ExpiresInSeconds = 900,
    string? SettingsJson = null);

public sealed record UpdatePaymentMethodRequest(
    string NameAr,
    string NameEn,
    string? DescriptionAr,
    string? DescriptionEn,
    string? IconKey,
    bool IsEnabled,
    int SortOrder,
    bool RequiresAuthenticatedUser,
    bool SupportsKiosk,
    bool SupportsMobile,
    bool SupportsWalletTopUp,
    int? MinAmountMinor,
    int? MaxAmountMinor,
    int ExpiresInSeconds,
    string? SettingsJson);

public sealed record UpdatePaymentMethodStatusRequest(bool IsEnabled);

public sealed record InitiatePaymentRequest(
    string PaymentMethodCode,
    string? IdempotencyKey = null,
    string? ReturnUrl = null);

public sealed record SubmitTransferProofRequest(
    string? SenderIdentifier,
    string? SenderReference);

public sealed record StaffPaymentDecisionRequest(string? Notes = null);

public sealed record ResolveReviewPaymentRequest(string Notes);

public sealed record PaymentTransactionResponse(
    Guid Id,
    PaymentPurpose Purpose,
    Guid? SessionId,
    Guid? UserId,
    string PaymentMethodCode,
    string ProviderKey,
    int AmountMinor,
    string Currency,
    PaymentStatus Status,
    string IdempotencyKey,
    string? ReferenceCode,
    PaymentActionType ActionType,
    string? ActionPayload,
    JsonElement? Metadata,
    DateTime? CustomerSubmittedAtUtc,
    string? SenderIdentifier,
    string? SenderReference,
    string? ReceiptNumber,
    Guid? ConfirmedByUserId,
    PaymentVerificationSource VerificationSource,
    string? FailureCode,
    string? FailureReason,
    string? ReviewNotes,
    DateTime? ExpiresAtUtc,
    DateTime CreatedAtUtc,
    DateTime? CompletedAtUtc);

public sealed record SessionPaymentSummaryDto(
    Guid PaymentId,
    string PaymentMethodCode,
    string ProviderKey,
    int AmountMinor,
    string Currency,
    PaymentStatus Status,
    string? ReferenceCode,
    PaymentActionType ActionType,
    string? ActionPayload,
    DateTime? CustomerSubmittedAtUtc,
    string? ReceiptNumber,
    DateTime? ExpiresAtUtc,
    DateTime CreatedAtUtc,
    DateTime? CompletedAtUtc);

public sealed record PaymentInitiationResponse(
    PaymentTransactionResponse Payment,
    CartSummaryResponse Session);

public sealed record CashierQueueItemResponse(
    Guid PaymentId,
    PaymentPurpose Purpose,
    Guid? SessionId,
    string? CartId,
    Guid? UserId,
    string? UserName,
    string PaymentMethodCode,
    string ProviderKey,
    int AmountMinor,
    string Currency,
    PaymentStatus Status,
    string? ReferenceCode,
    DateTime? CustomerSubmittedAtUtc,
    string? SenderIdentifier,
    string? SenderReference,
    DateTime? ExpiresAtUtc,
    DateTime CreatedAtUtc);

public sealed record PaymentReceiptResponse(
    Guid PaymentId,
    string ReceiptNumber,
    PaymentPurpose Purpose,
    Guid? SessionId,
    string? CartId,
    Guid? UserId,
    string? UserName,
    string PaymentMethodCode,
    string MethodNameAr,
    string MethodNameEn,
    int AmountMinor,
    string Currency,
    PaymentVerificationSource VerificationSource,
    DateTime PaidAtUtc,
    IReadOnlyList<SessionItemDto> Items);

public sealed record TransferInboxRequest(
    string ProviderKey,
    string RawMessage,
    string? ExternalEventId = null,
    DateTime? ReceivedAtUtc = null);

public sealed record TransferInboxResult(
    string Outcome,
    Guid? MatchedPaymentId,
    int? ParsedAmountMinor,
    string? ParsedSender,
    string? ParsedReferenceCode,
    string? Detail);

public sealed record TransferInboxAlertDto(
    string ProviderKey,
    string Outcome,
    int? ParsedAmountMinor,
    string? ParsedSender,
    string? ParsedReferenceCode,
    IReadOnlyList<Guid> CandidatePaymentIds,
    DateTime ReceivedAtUtc);

public sealed record ProviderWebhookResult(
    string Outcome,
    Guid? PaymentId,
    string? Detail);

public sealed record SessionClaimCodeResponse(
    Guid SessionId,
    string CartId,
    string ClaimCode,
    DateTime ExpiresAtUtc);

public sealed record ClaimSessionRequest(string ClaimCode);
