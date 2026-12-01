using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentValidation;
using Microsoft.Extensions.Options;
using SARE.Application.Common;
using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Application.DTOs.Payments;
using SARE.Domain.Cart;
using SARE.Domain.Enums;
using SARE.Domain.Payments;

namespace SARE.Application.Services.Payments;

public sealed partial class PaymentService(
    IPaymentRepository payments,
    IWalletRepository wallets,
    ISessionRepository sessions,
    ICartRepository carts,
    IUserRepository users,
    ISessionService sessionService,
    IPaymentMethodRegistry registry,
    ITransferNotificationParser transferParser,
    ICartNotificationService cartNotifications,
    IPaymentNotificationService paymentNotifications,
    IUnitOfWork uow,
    IOptions<PaymentOptions> options,
    TimeProvider timeProvider,
    IValidator<InitiatePaymentRequest> initiateValidator,
    IValidator<SubmitTransferProofRequest> proofValidator,
    IValidator<WalletTopUpRequest> topUpValidator,
    IValidator<TransferInboxRequest> transferInboxValidator,
    IValidator<ResolveReviewPaymentRequest> resolveReviewValidator) : IPaymentService
{
    public async Task<AvailablePaymentMethodsResponse> GetAvailableMethodsAsync(
        string? channel,
        Guid? sessionId,
        Guid? userId,
        CancellationToken ct = default)
    {
        Session? session = null;
        int? contextAmountMinor = null;
        Guid? effectiveUserId = userId;

        if (sessionId.HasValue)
        {
            session = await sessions.GetByIdAsync(sessionId.Value, ct)
                ?? throw new NotFoundException("Session", sessionId.Value);
            contextAmountMinor = await sessions.GetActiveItemsTotalAsync(session.Id, ct);
            effectiveUserId ??= session.UserId;
        }

        long? walletBalance = null;
        if (effectiveUserId.HasValue)
        {
            var wallet = await wallets.GetByUserIdAsync(effectiveUserId.Value, ct);
            walletBalance = wallet?.BalanceMinor ?? 0;
        }

        var normalizedChannel = channel?.Trim().ToLowerInvariant();
        var allEnabled = await payments.GetPaymentMethodsAsync(enabledOnly: true, ct);
        var list = new List<PaymentMethodResponse>();

        foreach (var method in allEnabled)
        {
            var handler = registry.Find(method.ProviderKey);
            if (handler is null || !handler.IsAvailable) continue;

            if (normalizedChannel == "kiosk" && !method.SupportsKiosk) continue;
            if (normalizedChannel == "mobile" && !method.SupportsMobile) continue;
            if (normalizedChannel == "topup" && !method.SupportsWalletTopUp) continue;

            var (eligible, reason) = EvaluateEligibility(method, effectiveUserId, contextAmountMinor, walletBalance);
            list.Add(new PaymentMethodResponse(
                method.Code,
                method.ProviderKey,
                method.NameAr,
                method.NameEn,
                method.DescriptionAr,
                method.DescriptionEn,
                method.IconKey,
                method.SortOrder,
                method.RequiresAuthenticatedUser,
                method.SupportsKiosk,
                method.SupportsMobile,
                method.SupportsWalletTopUp,
                handler.Capabilities.SupportsTransferProof,
                handler.Capabilities.IsAsynchronous,
                method.MinAmountMinor,
                method.MaxAmountMinor,
                method.ExpiresInSeconds,
                eligible,
                reason));
        }

        return new AvailablePaymentMethodsResponse(options.Value.DefaultCurrency, walletBalance, list);
    }

    public async Task<PaymentInitiationResponse> InitiateSessionPaymentAsync(
        Guid sessionId,
        InitiatePaymentRequest request,
        Guid? callerUserId,
        bool isDeviceOrAdmin,
        CancellationToken ct = default)
    {
        var normalizedCode = request.PaymentMethodCode.Trim().ToLowerInvariant();
        var normalized = request with
        {
            PaymentMethodCode = normalizedCode,
            IdempotencyKey = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? null : request.IdempotencyKey.Trim()
        };
        await initiateValidator.ValidateAndThrowAsync(normalized, ct);

        if (!string.IsNullOrWhiteSpace(normalized.IdempotencyKey))
        {
            var existing = await payments.GetTransactionByIdempotencyKeyAsync(normalized.IdempotencyKey, ct);
            if (existing is not null)
            {
                if (existing.Purpose != PaymentPurpose.SessionCheckout
                    || existing.SessionId != sessionId
                    || !string.Equals(existing.PaymentMethodCode, normalizedCode, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ConflictException("Idempotency key was already used for a different payment request.", "IDEMPOTENCY_KEY_REUSED");
                }

                await ExpireIfNeededAsync(existing, ct);
                var existingSummary = await sessionService.GetSessionSummaryAsync(sessionId, ct);
                return new PaymentInitiationResponse(ToResponse(existing), existingSummary);
            }
        }

        var session = await sessions.GetByIdAsync(sessionId, ct)
            ?? throw new NotFoundException("Session", sessionId);

        if (!isDeviceOrAdmin && (!callerUserId.HasValue || session.UserId != callerUserId.Value))
            throw new ForbiddenException("You do not have access to pay for this session.");

        var amountMinor = await EnsureSessionReadyForCheckoutAsync(session, expectedAmountMinor: null, ct);

        var activePending = await payments.GetActivePendingForSessionAsync(sessionId, ct);
        if (activePending is not null)
        {
            await ExpireIfNeededAsync(activePending, ct);
            if (activePending.Status == PaymentStatus.Pending)
            {
                throw new ConflictException(
                    "A pending payment already exists for this session. Cancel it before starting a new one.",
                    "PAYMENT_ALREADY_PENDING");
            }
        }

        var (method, handler) = await ResolveUsableMethodAsync(normalizedCode, amountMinor, forTopUp: false, ct);
        var payerUserId = session.UserId ?? (!isDeviceOrAdmin ? callerUserId : null);
        if (method.RequiresAuthenticatedUser && !payerUserId.HasValue)
            throw new BusinessRuleException("This payment method requires a registered customer account.", "AUTHENTICATION_REQUIRED");

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var currency = options.Value.DefaultCurrency;
        var expirationSeconds = method.ExpiresInSeconds > 0 ? method.ExpiresInSeconds : options.Value.DefaultExpirationSeconds;

        var transaction = new PaymentTransaction
        {
            Id = Guid.NewGuid(),
            Purpose = PaymentPurpose.SessionCheckout,
            SessionId = session.Id,
            UserId = payerUserId,
            PaymentMethodCode = method.Code,
            ProviderKey = method.ProviderKey,
            AmountMinor = amountMinor,
            Currency = currency,
            Status = PaymentStatus.Pending,
            IdempotencyKey = normalized.IdempotencyKey ?? Guid.NewGuid().ToString("N"),
            SessionVersionSnapshot = session.LastActivityAt.Ticks.ToString(CultureInfo.InvariantCulture),
            ExpiresAtUtc = now.AddSeconds(expirationSeconds),
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        var outcome = await handler.InitiateAsync(
            new PaymentInitiationContext(transaction, method, currency, now, normalized.ReturnUrl), ct);

        ApplyInitiationOutcome(transaction, outcome, now);

        if (outcome.RequiresWalletDebit)
        {
            await CompleteInstantWalletSessionPaymentAsync(session, transaction, payerUserId!.Value, now, ct);
        }
        else if (transaction.Status == PaymentStatus.Succeeded)
        {
            await CompleteInstantSessionPaymentAsync(session, transaction, now, ct);
        }
        else
        {
            await uow.ExecuteTransactionAsync(async () =>
            {
                await payments.AddTransactionAsync(transaction, ct);
                if (transaction.Status == PaymentStatus.Pending)
                {
                    await sessions.UpdateAsync(session, ct);
                }
            }, ct);
        }

        var summary = await sessionService.GetSessionSummaryAsync(session.Id, ct);
        await cartNotifications.NotifySessionUpdatedAsync(summary, ct);

        if (transaction.Status == PaymentStatus.Succeeded && !string.IsNullOrWhiteSpace(transaction.ReceiptNumber))
        {
            await PublishCartUpdatedAsync(summary.CartId, now, ct);
            await cartNotifications.NotifyCheckoutSuccessAsync(
                summary.CartId, summary.SessionId, transaction.AmountMinor, transaction.ReceiptNumber);
        }
        else if (transaction.Status == PaymentStatus.Pending && handler.Capabilities.SupportsManualConfirmation)
        {
            await NotifyCashierQueueAsync(transaction, ct);
        }

        return new PaymentInitiationResponse(ToResponse(transaction), summary);
    }

    public async Task<PaymentTransactionResponse> InitiateWalletTopUpAsync(
        Guid userId,
        WalletTopUpRequest request,
        CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            throw new UnauthorizedException("Authentication is required.");

        var normalizedCode = request.PaymentMethodCode.Trim().ToLowerInvariant();
        var normalized = request with
        {
            PaymentMethodCode = normalizedCode,
            IdempotencyKey = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? null : request.IdempotencyKey.Trim()
        };
        await topUpValidator.ValidateAndThrowAsync(normalized, ct);

        if (!string.IsNullOrWhiteSpace(normalized.IdempotencyKey))
        {
            var existing = await payments.GetTransactionByIdempotencyKeyAsync(normalized.IdempotencyKey, ct);
            if (existing is not null)
            {
                if (existing.Purpose != PaymentPurpose.WalletTopUp
                    || existing.UserId != userId
                    || existing.AmountMinor != normalized.AmountMinor
                    || !string.Equals(existing.PaymentMethodCode, normalizedCode, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ConflictException("Idempotency key was already used for a different top-up request.", "IDEMPOTENCY_KEY_REUSED");
                }

                await ExpireIfNeededAsync(existing, ct);
                return ToResponse(existing);
            }
        }

        var user = await users.GetByIdAsync(userId, ct)
            ?? throw new NotFoundException("User", userId);
        if (!user.IsActive)
            throw new BusinessRuleException("User account is inactive.", "USER_INACTIVE");

        var (method, handler) = await ResolveUsableMethodAsync(normalizedCode, normalized.AmountMinor, forTopUp: true, ct);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var currency = options.Value.DefaultCurrency;
        var expirationSeconds = method.ExpiresInSeconds > 0 ? method.ExpiresInSeconds : options.Value.DefaultExpirationSeconds;

        var transaction = new PaymentTransaction
        {
            Id = Guid.NewGuid(),
            Purpose = PaymentPurpose.WalletTopUp,
            SessionId = null,
            UserId = user.Id,
            PaymentMethodCode = method.Code,
            ProviderKey = method.ProviderKey,
            AmountMinor = normalized.AmountMinor,
            Currency = currency,
            Status = PaymentStatus.Pending,
            IdempotencyKey = normalized.IdempotencyKey ?? Guid.NewGuid().ToString("N"),
            ExpiresAtUtc = now.AddSeconds(expirationSeconds),
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        var outcome = await handler.InitiateAsync(
            new PaymentInitiationContext(transaction, method, currency, now), ct);
        ApplyInitiationOutcome(transaction, outcome, now);

        if (transaction.Status == PaymentStatus.Succeeded)
        {
            transaction.ReceiptNumber ??= GenerateReceiptNumber(now);
            transaction.CompletedAtUtc = now;
            await uow.ExecuteTransactionAsync(async () =>
            {
                await payments.AddTransactionAsync(transaction, ct);
                await CreditWalletInsideTransactionAsync(transaction, performedByUserId: null, now, ct);
            }, ct);
        }
        else
        {
            await payments.AddTransactionAsync(transaction, ct);
            if (transaction.Status == PaymentStatus.Pending && handler.Capabilities.SupportsManualConfirmation)
            {
                await NotifyCashierQueueAsync(transaction, ct);
            }
        }

        return ToResponse(transaction);
    }

    public async Task<PaymentTransactionResponse> SubmitTransferProofAsync(
        Guid sessionId,
        Guid paymentId,
        SubmitTransferProofRequest request,
        Guid? callerUserId,
        bool isDeviceOrAdmin,
        CancellationToken ct = default)
    {
        await proofValidator.ValidateAndThrowAsync(request, ct);

        var tx = await payments.GetTransactionByIdAsync(paymentId, ct)
            ?? throw new NotFoundException("PaymentTransaction", paymentId);

        if (tx.SessionId != sessionId)
            throw new NotFoundException("PaymentTransaction", paymentId);

        if (!isDeviceOrAdmin && (!callerUserId.HasValue || tx.UserId != callerUserId.Value))
            throw new ForbiddenException("You do not have access to update this payment.");

        await ExpireIfNeededAsync(tx, ct);
        if (tx.Status != PaymentStatus.Pending)
            throw new ConflictException($"Payment is in '{tx.Status}' state and cannot accept transfer proof.", "PAYMENT_NOT_PENDING");

        var handler = registry.GetRequired(tx.ProviderKey);
        if (!handler.Capabilities.SupportsTransferProof)
            throw new BusinessRuleException("This payment method does not use transfer proof submissions.", "TRANSFER_PROOF_NOT_SUPPORTED");

        var now = timeProvider.GetUtcNow().UtcDateTime;
        tx.CustomerSubmittedAtUtc = now;
        tx.SenderIdentifier = string.IsNullOrWhiteSpace(request.SenderIdentifier) ? tx.SenderIdentifier : request.SenderIdentifier.Trim();
        tx.SenderReference = string.IsNullOrWhiteSpace(request.SenderReference) ? tx.SenderReference : request.SenderReference.Trim();
        tx.UpdatedAtUtc = now;

        await payments.UpdateTransactionAsync(tx, ct);

        if (tx.SessionId.HasValue)
        {
            var session = await sessions.GetByIdAsync(tx.SessionId.Value, ct);
            if (session is not null)
            {
                await sessions.UpdateAsync(session, ct);
                var summary = await sessionService.GetSessionSummaryAsync(session.Id, ct);
                await cartNotifications.NotifySessionUpdatedAsync(summary, ct);
            }
        }

        await NotifyCashierQueueAsync(tx, ct);
        return ToResponse(tx);
    }

    public async Task<PaymentTransactionResponse> CancelPaymentAsync(
        Guid sessionId,
        Guid paymentId,
        Guid? callerUserId,
        bool isDeviceOrAdmin,
        string? reason = null,
        CancellationToken ct = default)
    {
        var tx = await payments.GetTransactionByIdAsync(paymentId, ct)
            ?? throw new NotFoundException("PaymentTransaction", paymentId);
        if (tx.SessionId != sessionId)
            throw new NotFoundException("PaymentTransaction", paymentId);

        if (!isDeviceOrAdmin && (!callerUserId.HasValue || tx.UserId != callerUserId.Value))
            throw new ForbiddenException("You do not have access to cancel this payment.");

        await ExpireIfNeededAsync(tx, ct);
        if (tx.Status is PaymentStatus.Cancelled or PaymentStatus.Expired)
            return ToResponse(tx);

        if (tx.Status != PaymentStatus.Pending)
            throw new ConflictException($"Cannot cancel payment in '{tx.Status}' state.", "PAYMENT_NOT_CANCELLABLE");

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var cancelCode = string.IsNullOrWhiteSpace(reason) ? "CANCELLED_BY_USER" : reason.Trim();
        var method = await payments.GetPaymentMethodByCodeAsync(tx.PaymentMethodCode, ct);
        var handler = registry.Find(tx.ProviderKey);

        if (method is not null && handler is not null)
        {
            try
            {
                await handler.CancelAsync(new PaymentCancellationContext(tx, method, cancelCode, now), ct);
            }
            catch
            {
                // Best effort cancellation with provider; local pending state still transitions safely.
            }
        }

        tx.Status = PaymentStatus.Cancelled;
        tx.FailureCode = cancelCode;
        tx.FailureReason = "Payment cancelled before confirmation.";
        tx.UpdatedAtUtc = now;

        await uow.ExecuteTransactionAsync(async () =>
        {
            await payments.UpdateTransactionAsync(tx, ct);
            var session = await sessions.GetByIdAsync(sessionId, ct);
            if (session is not null && session.Status == SessionStatus.Open)
            {
                await sessions.UpdateAsync(session, ct);
            }
        }, ct);

        var summary = await sessionService.GetSessionSummaryAsync(sessionId, ct);
        await cartNotifications.NotifySessionUpdatedAsync(summary, ct);
        if (handler?.Capabilities.SupportsManualConfirmation == true)
        {
            await NotifyCashierQueueAsync(tx, ct);
        }

        return ToResponse(tx);
    }

    public async Task<bool> CancelPendingForSessionAsync(Guid sessionId, string reasonCode, CancellationToken ct = default)
    {
        var activePending = await StagePendingCancellationForSessionAsync(sessionId, reasonCode, ct);
        if (activePending is null) return false;

        await payments.UpdateTransactionAsync(activePending, ct);
        await FinalizePendingCancellationAsync(activePending, reasonCode, ct);
        return true;
    }

    public async Task<PaymentTransaction?> StagePendingCancellationForSessionAsync(
        Guid sessionId,
        string reasonCode,
        CancellationToken ct = default)
    {
        var activePending = await payments.GetActivePendingForSessionAsync(sessionId, ct);
        if (activePending is null) return null;

        var now = timeProvider.GetUtcNow().UtcDateTime;
        activePending.Status = PaymentStatus.Cancelled;
        activePending.FailureCode = reasonCode;
        activePending.FailureReason = "Pending payment automatically cancelled because the basket changed.";
        activePending.UpdatedAtUtc = now;
        return activePending;
    }

    public async Task FinalizePendingCancellationAsync(
        PaymentTransaction cancelledTransaction,
        string reasonCode,
        CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var method = await payments.GetPaymentMethodByCodeAsync(cancelledTransaction.PaymentMethodCode, ct);
        var handler = registry.Find(cancelledTransaction.ProviderKey);

        if (method is not null && handler is not null)
        {
            try
            {
                await handler.CancelAsync(new PaymentCancellationContext(cancelledTransaction, method, reasonCode, now), ct);
            }
            catch
            {
                // Best effort external cancel.
            }
        }

        if (handler?.Capabilities.SupportsManualConfirmation == true)
        {
            await NotifyCashierQueueAsync(cancelledTransaction, ct);
        }
    }

    public async Task<IReadOnlyList<PaymentTransactionResponse>> GetSessionPaymentsAsync(
        Guid sessionId,
        Guid? callerUserId,
        bool isStaffOrDevice,
        CancellationToken ct = default)
    {
        var session = await sessions.GetByIdAsync(sessionId, ct)
            ?? throw new NotFoundException("Session", sessionId);

        if (!isStaffOrDevice && (!callerUserId.HasValue || session.UserId != callerUserId.Value))
            throw new ForbiddenException("You do not have access to this session's payments.");

        var list = await payments.GetTransactionsBySessionIdAsync(sessionId, ct);
        foreach (var tx in list)
            await ExpireIfNeededAsync(tx, ct);

        return list.Select(ToResponse).ToList();
    }

    public async Task<PaymentTransactionResponse?> GetLatestSessionPaymentAsync(Guid sessionId, CancellationToken ct = default)
    {
        var list = await payments.GetTransactionsBySessionIdAsync(sessionId, ct);
        var latest = list.FirstOrDefault();
        if (latest is null) return null;
        await ExpireIfNeededAsync(latest, ct);
        return ToResponse(latest);
    }

    public async Task<PaymentTransactionResponse> GetPaymentAsync(
        Guid paymentId,
        Guid? callerUserId,
        bool isStaffOrAdmin,
        CancellationToken ct = default)
    {
        var tx = await payments.GetTransactionByIdAsync(paymentId, ct)
            ?? throw new NotFoundException("PaymentTransaction", paymentId);

        await EnsureCanReadTransactionAsync(tx, callerUserId, isStaffOrAdmin, ct);
        await ExpireIfNeededAsync(tx, ct);
        return ToResponse(tx);
    }

    public async Task<PaymentReceiptResponse> GetReceiptAsync(
        Guid paymentId,
        Guid? callerUserId,
        bool isStaffOrAdmin,
        CancellationToken ct = default)
    {
        var tx = await payments.GetTransactionByIdAsync(paymentId, ct)
            ?? throw new NotFoundException("PaymentTransaction", paymentId);

        await EnsureCanReadTransactionAsync(tx, callerUserId, isStaffOrAdmin, ct);

        if (tx.Status != PaymentStatus.Succeeded || string.IsNullOrWhiteSpace(tx.ReceiptNumber))
            throw new ConflictException("Receipt is only available for succeeded payments.", "RECEIPT_NOT_AVAILABLE");

        var method = await payments.GetPaymentMethodByCodeAsync(tx.PaymentMethodCode, ct);
        string? cartId = null;
        string? userName = null;
        IReadOnlyList<SARE.Application.DTOs.Cart.SessionItemDto> items = [];

        if (tx.SessionId.HasValue)
        {
            var summary = await sessionService.GetSessionSummaryAsync(tx.SessionId.Value, ct);
            cartId = summary.CartId;
            userName = summary.UserName;
            items = summary.Items;
        }
        else if (tx.UserId.HasValue)
        {
            var user = await users.GetByIdAsync(tx.UserId.Value, ct);
            userName = user?.Name;
        }

        return new PaymentReceiptResponse(
            tx.Id,
            tx.ReceiptNumber,
            tx.Purpose,
            tx.SessionId,
            cartId,
            tx.UserId,
            userName,
            tx.PaymentMethodCode,
            method?.NameAr ?? tx.PaymentMethodCode,
            method?.NameEn ?? tx.PaymentMethodCode,
            tx.AmountMinor,
            tx.Currency,
            tx.VerificationSource,
            tx.CompletedAtUtc ?? tx.UpdatedAtUtc,
            items);
    }

    private async Task EnsureCanReadTransactionAsync(
        PaymentTransaction tx,
        Guid? callerUserId,
        bool isStaffOrAdmin,
        CancellationToken ct)
    {
        if (isStaffOrAdmin) return;
        if (callerUserId.HasValue && tx.UserId == callerUserId.Value) return;
        if (callerUserId.HasValue && tx.SessionId.HasValue)
        {
            var session = await sessions.GetByIdAsync(tx.SessionId.Value, ct);
            if (session is not null && session.UserId == callerUserId.Value) return;
        }

        throw new ForbiddenException("You do not have access to this payment.");
    }

    private static (bool Eligible, string? Reason) EvaluateEligibility(
        PaymentMethod method,
        Guid? userId,
        int? amountMinor,
        long? walletBalanceMinor)
    {
        if (method.RequiresAuthenticatedUser && !userId.HasValue)
            return (false, "AUTHENTICATION_REQUIRED");
        if (amountMinor.HasValue)
        {
            if (amountMinor.Value <= 0)
                return (false, "EMPTY_CART");
            if (method.MinAmountMinor.HasValue && amountMinor.Value < method.MinAmountMinor.Value)
                return (false, "BELOW_MIN_AMOUNT");
            if (method.MaxAmountMinor.HasValue && amountMinor.Value > method.MaxAmountMinor.Value)
                return (false, "ABOVE_MAX_AMOUNT");
            if (string.Equals(method.ProviderKey, "wallet", StringComparison.OrdinalIgnoreCase)
                && walletBalanceMinor.HasValue && walletBalanceMinor.Value < amountMinor.Value)
            {
                return (false, "INSUFFICIENT_WALLET_BALANCE");
            }
        }

        return (true, null);
    }

    private async Task<(PaymentMethod Method, IPaymentMethodHandler Handler)> ResolveUsableMethodAsync(
        string code,
        int amountMinor,
        bool forTopUp,
        CancellationToken ct)
    {
        var method = await payments.GetPaymentMethodByCodeAsync(code, ct)
            ?? throw new NotFoundException("PaymentMethod", code);

        if (!method.IsEnabled)
            throw new ConflictException($"Payment method '{method.Code}' is currently disabled.", "PAYMENT_METHOD_DISABLED");

        if (forTopUp && !method.SupportsWalletTopUp)
            throw new BusinessRuleException($"Payment method '{method.Code}' cannot be used for wallet top-up.", "TOPUP_NOT_SUPPORTED");

        var handler = registry.GetRequired(method.ProviderKey);
        if (!handler.IsAvailable)
            throw new ConflictException($"Payment provider '{method.ProviderKey}' is currently unavailable.", "PAYMENT_METHOD_UNAVAILABLE");

        if (method.MinAmountMinor.HasValue && amountMinor < method.MinAmountMinor.Value)
            throw new BusinessRuleException($"Amount is below minimum ({method.MinAmountMinor.Value}) for '{method.Code}'.", "BELOW_MIN_AMOUNT");

        if (method.MaxAmountMinor.HasValue && amountMinor > method.MaxAmountMinor.Value)
            throw new BusinessRuleException($"Amount exceeds maximum ({method.MaxAmountMinor.Value}) for '{method.Code}'.", "ABOVE_MAX_AMOUNT");

        return (method, handler);
    }

    private static void ApplyInitiationOutcome(PaymentTransaction tx, PaymentInitiationOutcome outcome, DateTime now)
    {
        tx.Status = outcome.ResultingStatus;
        tx.ActionType = outcome.ActionType;
        tx.ActionPayload = outcome.ActionPayload;
        tx.ReferenceCode = outcome.ReferenceCode;
        tx.ProviderTransactionId = outcome.ProviderTransactionId;
        tx.MetadataJson = outcome.MetadataJson;
        tx.VerificationSource = outcome.VerificationSource;
        tx.FailureCode = outcome.FailureCode;
        tx.FailureReason = outcome.FailureReason;
        tx.UpdatedAtUtc = now;
        if (outcome.ResultingStatus == PaymentStatus.Succeeded)
        {
            tx.ReceiptNumber = GenerateReceiptNumber(now);
            tx.CompletedAtUtc = now;
        }
    }

    internal static PaymentTransactionResponse ToResponse(PaymentTransaction tx)
    {
        JsonElement? metadata = null;
        if (!string.IsNullOrWhiteSpace(tx.MetadataJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(tx.MetadataJson);
                metadata = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                metadata = null;
            }
        }

        return new PaymentTransactionResponse(
            tx.Id,
            tx.Purpose,
            tx.SessionId,
            tx.UserId,
            tx.PaymentMethodCode,
            tx.ProviderKey,
            tx.AmountMinor,
            tx.Currency,
            tx.Status,
            tx.IdempotencyKey,
            tx.ReferenceCode,
            tx.ActionType,
            tx.ActionPayload,
            metadata,
            tx.CustomerSubmittedAtUtc,
            tx.SenderIdentifier,
            tx.SenderReference,
            tx.ReceiptNumber,
            tx.ConfirmedByUserId,
            tx.VerificationSource,
            tx.FailureCode,
            tx.FailureReason,
            tx.ReviewNotes,
            tx.ExpiresAtUtc,
            tx.CreatedAtUtc,
            tx.CompletedAtUtc);
    }

    public static SessionPaymentSummaryDto ToSessionSummaryDto(PaymentTransaction tx) => new(
        tx.Id,
        tx.PaymentMethodCode,
        tx.ProviderKey,
        tx.AmountMinor,
        tx.Currency,
        tx.Status,
        tx.ReferenceCode,
        tx.ActionType,
        tx.ActionPayload,
        tx.CustomerSubmittedAtUtc,
        tx.ReceiptNumber,
        tx.ExpiresAtUtc,
        tx.CreatedAtUtc,
        tx.CompletedAtUtc);

    private static string GenerateReceiptNumber(DateTime utcNow)
    {
        var suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(4));
        return $"RCP-{utcNow:yyyyMMdd}-{suffix}";
    }
}
