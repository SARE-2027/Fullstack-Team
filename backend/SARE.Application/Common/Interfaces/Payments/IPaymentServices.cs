using SARE.Application.DTOs.Payments;
using SARE.Domain.Enums;
using SARE.Domain.Payments;

namespace SARE.Application.Common.Interfaces.Payments;

public interface IPaymentMethodRegistry
{
    IPaymentMethodHandler? Find(string providerKey);
    IPaymentMethodHandler GetRequired(string providerKey);
    IReadOnlyCollection<string> RegisteredProviders { get; }
    bool IsRegistered(string providerKey);
}

public interface IPaymentRepository
{
    Task<List<PaymentMethod>> GetPaymentMethodsAsync(bool enabledOnly, CancellationToken ct = default);
    Task<PaymentMethod?> GetPaymentMethodByCodeAsync(string code, CancellationToken ct = default);
    Task AddPaymentMethodAsync(PaymentMethod method, CancellationToken ct = default);
    Task UpdatePaymentMethodAsync(PaymentMethod method, CancellationToken ct = default);

    Task<PaymentTransaction?> GetTransactionByIdAsync(Guid paymentId, CancellationToken ct = default);
    Task<PaymentTransaction?> GetTransactionByIdempotencyKeyAsync(string idempotencyKey, CancellationToken ct = default);
    Task<PaymentTransaction?> GetTransactionByReferenceCodeAsync(string referenceCode, CancellationToken ct = default);
    Task<PaymentTransaction?> GetTransactionByProviderIdAsync(string providerKey, string providerTransactionId, CancellationToken ct = default);
    Task<List<PaymentTransaction>> GetTransactionsBySessionIdAsync(Guid sessionId, CancellationToken ct = default);
    Task<PaymentTransaction?> GetActivePendingForSessionAsync(Guid sessionId, CancellationToken ct = default);
    Task<bool> HasSucceededPaymentForSessionAsync(Guid sessionId, CancellationToken ct = default);
    Task<List<PaymentTransaction>> GetPendingQueueAsync(CancellationToken ct = default);
    Task<List<PaymentTransaction>> GetPendingByProviderAndAmountAsync(string providerKey, int amountMinor, CancellationToken ct = default);
    Task<List<PaymentTransaction>> GetNeedsReviewTransactionsAsync(CancellationToken ct = default);

    Task AddTransactionAsync(PaymentTransaction transaction, CancellationToken ct = default);
    Task UpdateTransactionAsync(PaymentTransaction transaction, CancellationToken ct = default);
    Task<bool> TryUpdateTransactionAsync(PaymentTransaction transaction, CancellationToken ct = default);
    Task<bool> TryUpdateTransactionsAsync(IReadOnlyCollection<PaymentTransaction> transactions, CancellationToken ct = default);

    Task<PaymentWebhookEvent?> GetWebhookEventAsync(string providerKey, string externalEventId, CancellationToken ct = default);
    Task AddWebhookEventAsync(PaymentWebhookEvent webhookEvent, CancellationToken ct = default);
}

public interface IWalletRepository
{
    Task<UserWallet?> GetByUserIdAsync(Guid userId, CancellationToken ct = default);
    Task<List<WalletLedgerEntry>> GetLedgerEntriesAsync(Guid userId, int limit, CancellationToken ct = default);
    Task<WalletLedgerEntry?> GetLedgerEntryByIdempotencyKeyAsync(string idempotencyKey, CancellationToken ct = default);
    Task AddWalletAsync(UserWallet wallet, CancellationToken ct = default);
    Task UpdateWalletAsync(UserWallet wallet, CancellationToken ct = default);
    Task AddLedgerEntryAsync(WalletLedgerEntry entry, CancellationToken ct = default);
}

public interface IPaymentNotificationService
{
    Task NotifyCashierPaymentUpdatedAsync(CashierQueueItemResponse item, CancellationToken ct = default);
    Task NotifyTransferInboxAlertAsync(TransferInboxAlertDto alert, CancellationToken ct = default);
}

public interface IPaymentService
{
    Task<AvailablePaymentMethodsResponse> GetAvailableMethodsAsync(
        string? channel,
        Guid? sessionId,
        Guid? userId,
        CancellationToken ct = default);

    Task<PaymentInitiationResponse> InitiateSessionPaymentAsync(
        Guid sessionId,
        InitiatePaymentRequest request,
        Guid? callerUserId,
        bool isDeviceOrAdmin,
        CancellationToken ct = default);

    Task<PaymentTransactionResponse> InitiateWalletTopUpAsync(
        Guid userId,
        WalletTopUpRequest request,
        CancellationToken ct = default);

    Task<PaymentTransactionResponse> SubmitTransferProofAsync(
        Guid sessionId,
        Guid paymentId,
        SubmitTransferProofRequest request,
        Guid? callerUserId,
        bool isDeviceOrAdmin,
        CancellationToken ct = default);

    Task<PaymentTransactionResponse> CancelPaymentAsync(
        Guid sessionId,
        Guid paymentId,
        Guid? callerUserId,
        bool isDeviceOrAdmin,
        string? reason = null,
        CancellationToken ct = default);

    Task<bool> CancelPendingForSessionAsync(
        Guid sessionId,
        string reasonCode,
        CancellationToken ct = default);

    Task<PaymentTransaction?> StagePendingCancellationForSessionAsync(
        Guid sessionId,
        string reasonCode,
        CancellationToken ct = default);

    Task FinalizePendingCancellationAsync(
        PaymentTransaction cancelledTransaction,
        string reasonCode,
        CancellationToken ct = default);

    Task<IReadOnlyList<PaymentTransactionResponse>> GetSessionPaymentsAsync(
        Guid sessionId,
        Guid? callerUserId,
        bool isStaffOrDevice,
        CancellationToken ct = default);

    Task<PaymentTransactionResponse?> GetLatestSessionPaymentAsync(
        Guid sessionId,
        CancellationToken ct = default);

    Task<PaymentTransactionResponse> GetPaymentAsync(
        Guid paymentId,
        Guid? callerUserId,
        bool isStaffOrAdmin,
        CancellationToken ct = default);

    Task<PaymentReceiptResponse> GetReceiptAsync(
        Guid paymentId,
        Guid? callerUserId,
        bool isStaffOrAdmin,
        CancellationToken ct = default);

    Task<IReadOnlyList<CashierQueueItemResponse>> GetCashierPendingQueueAsync(CancellationToken ct = default);

    Task<CashierQueueItemResponse> GetCashierPaymentByReferenceAsync(string referenceCode, CancellationToken ct = default);

    Task<PaymentTransactionResponse> ConfirmCashierPaymentAsync(
        Guid paymentId,
        Guid staffUserId,
        StaffPaymentDecisionRequest? request = null,
        CancellationToken ct = default);

    Task<PaymentTransactionResponse> RejectCashierPaymentAsync(
        Guid paymentId,
        Guid staffUserId,
        StaffPaymentDecisionRequest? request = null,
        CancellationToken ct = default);

    Task<TransferInboxResult> ProcessTransferInboxAsync(
        TransferInboxRequest request,
        string? providedSecret,
        CancellationToken ct = default);

    Task<ProviderWebhookResult> ProcessProviderWebhookAsync(
        string providerKey,
        string rawBody,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken ct = default);

    Task<PaymentTransactionResponse> SimulateMockOutcomeAsync(
        Guid paymentId,
        bool succeed,
        string? reason = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<PaymentTransactionResponse>> GetNeedsReviewPaymentsAsync(CancellationToken ct = default);

    Task<PaymentTransactionResponse> ResolveReviewPaymentAsync(
        Guid paymentId,
        Guid adminUserId,
        ResolveReviewPaymentRequest request,
        CancellationToken ct = default);
}

public interface IWalletService
{
    Task<WalletResponse> GetWalletAsync(Guid userId, int historyLimit = 25, CancellationToken ct = default);
    Task<WalletResponse> AdminCashTopUpAsync(Guid userId, AdminWalletTopUpRequest request, Guid staffUserId, CancellationToken ct = default);
}

public interface IPaymentMethodAdminService
{
    Task<IReadOnlyList<PaymentMethodAdminResponse>> GetAllAsync(CancellationToken ct = default);
    Task<PaymentMethodAdminResponse> GetByCodeAsync(string code, CancellationToken ct = default);
    Task<PaymentMethodAdminResponse> CreateAsync(CreatePaymentMethodRequest request, CancellationToken ct = default);
    Task<PaymentMethodAdminResponse> UpdateAsync(string code, UpdatePaymentMethodRequest request, CancellationToken ct = default);
    Task<PaymentMethodAdminResponse> UpdateStatusAsync(string code, UpdatePaymentMethodStatusRequest request, CancellationToken ct = default);
}

public interface ISessionClaimService
{
    Task<SessionClaimCodeResponse> CreateClaimCodeAsync(Guid sessionId, string cartId, CancellationToken ct = default);
    Task<SARE.Application.DTOs.Cart.CartSummaryResponse> ClaimSessionAsync(Guid sessionId, string claimCode, Guid userId, CancellationToken ct = default);
    Task<SARE.Application.DTOs.Cart.CartSummaryResponse> AttachCustomerByNfcAsync(Guid sessionId, string cartId, string nfcUid, CancellationToken ct = default);
}

public sealed record ParsedTransferNotification(
    bool Parsed,
    string ProviderKey,
    int? AmountMinor,
    string? SenderIdentifier,
    string? ReferenceCode,
    string? FailureReason = null);

public interface ITransferNotificationParser
{
    ParsedTransferNotification Parse(string providerKey, string rawMessage);
}
