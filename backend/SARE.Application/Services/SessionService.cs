using FluentValidation;
using SARE.Application.Common;
using SARE.Application.Common.DTOs;
using SARE.Application.Common.Exceptions;
using ValidationException = SARE.Application.Common.Exceptions.ValidationException;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Application.DTOs.Cart;
using SARE.Application.DTOs.Payments;
using SARE.Domain.Cart;
using SARE.Domain.Enums;
using SARE.Domain.Payments;
using SARE.Domain.Users;

namespace SARE.Application.Services;

public class SessionService(
    ICartRepository carts,
    ISessionRepository sessions,
    IUserRepository users,
    ICartNotificationService cartNotifications,
    IUnitOfWork uow,
    IValidator<StartSessionRequest>? startValidator = null,
    IValidator<CloseSessionRequest>? closeValidator = null,
    IValidator<SessionQuery>? queryValidator = null,
    IPaymentRepository? payments = null,
    IPaymentNotificationService? paymentNotifications = null,
    IPaymentMethodRegistry? paymentRegistry = null,
    TimeProvider? timeProvider = null) : ISessionService
{
    private DateTime UtcNow() => (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    private async Task PublishCartUpdatedAsync(string cartId, CancellationToken ct)
    {
        var snapshot = await carts.GetFleetSnapshotByIdAsync(cartId, ct);
        if (snapshot is not null)
            await cartNotifications.NotifyCartUpdatedAsync(CartFleetRules.ToResponse(snapshot, UtcNow()), ct);
    }

    public async Task<PagedResponse<CartSummaryResponse>> GetSessionsAsync(
        SessionQuery? query = null,
        CancellationToken ct = default)
    {
        query ??= new SessionQuery();
        if (queryValidator is not null)
            await queryValidator.ValidateAndThrowAsync(query, ct);

        return await sessions.GetPagedSummariesAsync(query, ct);
    }

    public async Task<CartSummaryResponse> StartSessionAsync(
        StartSessionRequest request,
        CancellationToken ct = default)
    {
        if (startValidator is not null)
        {
            var valResult = await startValidator.ValidateAsync(request, ct);
            if (!valResult.IsValid)
                throw new ValidationException(valResult.Errors);
        }

        // 1. فحص وجود السلة وحالتها
        var cart = await carts.GetByIdAsync(request.CartId, ct)
            ?? throw new NotFoundException("Cart", request.CartId);

        if (cart.Status == CartStatus.Disabled)
            throw new BusinessRuleException($"Cart '{request.CartId}' is currently disabled.");

        // 2. Ensure the cart does not already have an active session
        var activeSession = await sessions.GetActiveByCartIdAsync(request.CartId, ct);
        if (activeSession is not null)
            throw new ConflictException($"Cart '{request.CartId}' already has an active session.");

        // 3. Resolve optional user by UserId or NFC UID
        User? user = null;
        if (request.UserId.HasValue)
            user = await users.GetByIdAsync(request.UserId.Value, ct)
                ?? throw new NotFoundException("User", request.UserId.Value);
        if (!string.IsNullOrWhiteSpace(request.NfcUid))
        {
            var trimmedNfc = request.NfcUid.Trim();
            user = await users.GetByNfcUidAsync(trimmedNfc, ct)
                ?? throw new NotFoundException($"NFC card '{trimmedNfc}' is not registered to any user.");
        }
        if (user is { IsActive: false }) throw new BusinessRuleException("User account is inactive.");

        // 4. إنشاء الجلسة الجديدة
        var now = UtcNow();
        var session = new Session
        {
            Id = Guid.NewGuid(),
            CartId = cart.Id,
            UserId = user?.Id,
            Status = SessionStatus.Open,
            TotalMinor = 0,
            StartedAt = now,
            LastActivityAt = now
        };

        // إضافة الجلسة كعملية ذرية نقية (تحديث LastSeenAt يخص فقط إشارات الـ Telemetry الحقيقية من العربة)
        await sessions.AddAsync(session, ct);

        // 5. إرجاع ملخص الجلسة وإشعار شاشة العربة
        var summary = await GetSessionSummaryAsync(session.Id, ct);

        await cartNotifications.NotifySessionUpdatedAsync(summary, ct);
        await PublishCartUpdatedAsync(cart.Id, ct);

        return summary;
    }

    public async Task<CartSummaryResponse> GetSessionSummaryAsync(
        Guid sessionId,
        CancellationToken ct = default)
    {
        return await sessions.GetSummaryAsync(sessionId, ct)
            ?? throw new NotFoundException("Session", sessionId);
    }

    public async Task<CartSummaryResponse> GetActiveSessionByCartIdAsync(
        string cartId,
        CancellationToken ct = default)
    {
        var cart = await carts.GetByIdAsync(cartId, ct)
            ?? throw new NotFoundException("Cart", cartId);

        return await sessions.GetActiveSummaryByCartIdAsync(cartId, ct)
            ?? throw new NotFoundException($"No active session found for cart '{cartId}'.");
    }

    public async Task<CartSummaryResponse> CloseSessionAsync(
        Guid sessionId,
        CloseSessionRequest? request = null,
        CancellationToken ct = default)
    {
        if (request is not null && closeValidator is not null)
        {
            var valResult = await closeValidator.ValidateAsync(request, ct);
            if (!valResult.IsValid)
                throw new ValidationException(valResult.Errors);
        }
        if (request?.Reason == CloseReason.Paid)
            throw new BusinessRuleException(
                "Manual session close cannot use the 'Paid' reason; complete a payment instead.",
                "MANUAL_PAID_CLOSE_FORBIDDEN");

        // 1. Load session for update; total is computed from saved line-item prices
        var session = await sessions.GetByIdAsync(sessionId, ct);
        if (session is null)
            throw new NotFoundException("Session", sessionId);

        // 2. Ensure the session is still open
        if (session.Status != SessionStatus.Open)
            throw new ConflictException($"Session '{sessionId}' is already closed with status '{session.Status}'.");
        if (await sessions.HasPendingChangesAsync(sessionId, ct))
            throw new ConflictException("Resolve pending movements and removal requests before closing.", "PENDING_CHANGES");
        if (session.LastMovementSequence > 0 && session.BasketWeightG.HasValue)
        {
            var insideWeights = await sessions.GetInsideWeightSnapshotsAsync(sessionId, ct);
            if (insideWeights.Any(item => !item.ExpectedWeightG.HasValue))
                throw new ConflictException("Basket weight is not reconciled.", "BASKET_WEIGHT_MISMATCH");

            var range = CartWeightPolicy.Sum(insideWeights
                .Select(item => CartWeightRange.For(item.ExpectedWeightG, item.WeightTolerancePercent)));
            if (!range.Contains(session.BasketWeightG.Value))
                throw new ConflictException("Basket weight is not reconciled.", "BASKET_WEIGHT_MISMATCH");
        }

        // 3. التحقق من وجود الموظف المغلق (إن وجد)
        if (request?.ClosedByUserId.HasValue == true)
        {
            var closer = await users.GetByIdAsync(request.ClosedByUserId.Value, ct);
            if (closer is null)
                throw new NotFoundException("User", request.ClosedByUserId.Value);
        }

        // 4. تحديث حالة الجلسة ووقت الإغلاق
        var now = UtcNow();
        session.Status = request?.Reason == CloseReason.Abandoned
            ? SessionStatus.Abandoned
            : SessionStatus.Closed;

        session.ClosedAt = now;
        session.LastActivityAt = now;
        session.ClosedBy = request?.ClosedByUserId;
        session.CloseReason = request?.Reason ?? (request?.ClosedByUserId.HasValue == true ? CloseReason.StaffClosed : null);

        // إعادة احتساب إجمالي الفاتورة المالي الفعلي من واقع أصناف السلة النشطة لضمان النزاهة المالية
        session.TotalMinor = await sessions.GetActiveItemsTotalAsync(sessionId, ct);

        // After the shopper's session ends, disable the cart only when its battery is critically low.
        var cart = await carts.GetByIdAsync(session.CartId, ct);
        var shouldDisableCart = cart is not null
            && cart.Status != CartStatus.Disabled
            && cart.BatteryPct is <= CartFleetRules.LowBatteryThresholdPct;
        if (shouldDisableCart)
        {
            cart!.Status = CartStatus.Disabled;
        }

        PaymentTransaction? cancelledPayment = null;
        await uow.ExecuteTransactionAsync(async () =>
        {
            await sessions.UpdateAsync(session, ct);
            if (shouldDisableCart)
            {
                await carts.UpdateAsync(cart!, ct);
            }
            if (payments is not null)
            {
                var pendingPayment = await payments.GetActivePendingForSessionAsync(session.Id, ct);
                if (pendingPayment is not null)
                {
                    pendingPayment.Status = PaymentStatus.Cancelled;
                    pendingPayment.FailureCode = "SESSION_CLOSED";
                    pendingPayment.FailureReason = "Pending payment cancelled because the session was closed.";
                    pendingPayment.UpdatedAtUtc = now;
                    await payments.UpdateTransactionAsync(pendingPayment, ct);
                    cancelledPayment = pendingPayment;
                }
            }
        }, ct);

        // Read and publish the committed state after the whole transaction succeeds.
        var summary = await GetSessionSummaryAsync(session.Id, ct);

        await cartNotifications.NotifySessionUpdatedAsync(summary, ct);
        await PublishCartUpdatedAsync(session.CartId, ct);

        if (cancelledPayment is not null && paymentNotifications is not null
            && (paymentRegistry is null
                || paymentRegistry.Find(cancelledPayment.ProviderKey)?.Capabilities.SupportsManualConfirmation == true))
        {
            await paymentNotifications.NotifyCashierPaymentUpdatedAsync(new CashierQueueItemResponse(
                cancelledPayment.Id,
                cancelledPayment.Purpose,
                cancelledPayment.SessionId,
                summary.CartId,
                cancelledPayment.UserId,
                summary.UserName,
                cancelledPayment.PaymentMethodCode,
                cancelledPayment.ProviderKey,
                cancelledPayment.AmountMinor,
                cancelledPayment.Currency,
                cancelledPayment.Status,
                cancelledPayment.ReferenceCode,
                cancelledPayment.CustomerSubmittedAtUtc,
                cancelledPayment.SenderIdentifier,
                cancelledPayment.SenderReference,
                cancelledPayment.ExpiresAtUtc,
                cancelledPayment.CreatedAtUtc), ct);
        }

        return summary;
    }
}
