using System.Security.Cryptography;
using FluentValidation;
using SARE.Application.Common;
using SARE.Application.Common.Exceptions;
using ValidationException = SARE.Application.Common.Exceptions.ValidationException;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Security;
using SARE.Application.DTOs.Cart;
using SARE.Domain.Cart;
using SARE.Domain.Enums;

namespace SARE.Application.Services;

public class CartService(
    ICartNotificationService notifications,
    ISessionService sessionService,
    ISessionRepository sessions,
    ICartRepository cartRepository,
    IValidator<CreateCartRequest> createCartValidator,
    IValidator<UpdateCartStatusRequest>? updateStatusValidator = null,
    IValidator<UpdateCartTelemetryRequest>? telemetryValidator = null,
    IHardwarePresenceTracker? presenceTracker = null,
    TimeProvider? timeProvider = null) : ICartService
{
    private DateTime UtcNow() => (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    public async Task<CartRegistrationResponse> RegisterCartAsync(CreateCartRequest request, CancellationToken cancellationToken = default)
    {
        var swVersion = request.SwVersion?.Trim();
        request = request with { SwVersion = string.IsNullOrEmpty(swVersion) ? null : swVersion };
        await createCartValidator.ValidateAndThrowAsync(request, cancellationToken);

        var hardwareToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var cart = new Cart
        {
            Id = Guid.NewGuid().ToString("N"),
            TokenHash = TokenHasher.HashToken(hardwareToken),
            Status = CartStatus.Active,
            SwVersion = request.SwVersion
        };

        await cartRepository.AddAsync(cart, cancellationToken);
        await PublishCartUpdatedAsync(cart.Id, cancellationToken);

        return new CartRegistrationResponse(cart.Id, hardwareToken, "active", cart.SwVersion);
    }

    public async Task<CartTokenRotationResponse> RotateCartTokenAsync(string cartId, CancellationToken cancellationToken = default)
    {
        var cart = await cartRepository.GetByIdAsync(cartId, cancellationToken)
            ?? throw new NotFoundException("Cart", cartId);

        var hardwareToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        cart.TokenHash = TokenHasher.HashToken(hardwareToken);
        await cartRepository.UpdateAsync(cart, cancellationToken);
        await notifications.RevokeCartConnectionsAsync(cart.Id, cancellationToken);

        return new CartTokenRotationResponse(cart.Id, hardwareToken, UtcNow());
    }

    public async Task<CartTelemetryResponse> UpdateCartTelemetryAsync(
        string cartId,
        UpdateCartTelemetryRequest request,
        string? hardwareToken = null,
        CancellationToken ct = default)
    {
        request = request with { SwVersion = TrimToNull(request.SwVersion) };
        if (telemetryValidator is not null)
        {
            var valResult = await telemetryValidator.ValidateAsync(request, ct);
            if (!valResult.IsValid)
                throw new ValidationException(valResult.Errors);
        }

        // Uniform 401 before revealing cart existence or allowing null-token carts.
        var cart = await cartRepository.GetByIdAsync(cartId, ct);
        if (cart is null || string.IsNullOrWhiteSpace(cart.TokenHash) || string.IsNullOrWhiteSpace(hardwareToken)
            || !TokenHasher.VerifyToken(hardwareToken, cart.TokenHash))
        {
            throw new UnauthorizedException("Cart authentication token (X-Cart-Token) is missing or invalid.", "INVALID_CART_TOKEN");
        }

        return await ApplyTelemetryAsync(cart, request, ct);
    }

    public async Task<CartTelemetryResponse> UpdateAuthenticatedTelemetryAsync(
        string cartId,
        UpdateCartTelemetryRequest request,
        CancellationToken ct = default)
    {
        request = request with { SwVersion = TrimToNull(request.SwVersion) };
        if (telemetryValidator is not null)
        {
            var valResult = await telemetryValidator.ValidateAsync(request, ct);
            if (!valResult.IsValid)
                throw new ValidationException(valResult.Errors);
        }

        var cart = await cartRepository.GetByIdAsync(cartId, ct)
            ?? throw new NotFoundException("Cart", cartId);

        return await ApplyTelemetryAsync(cart, request, ct);
    }

    private static string? TrimToNull(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private async Task<CartTelemetryResponse> ApplyTelemetryAsync(
        Cart cart,
        UpdateCartTelemetryRequest request,
        CancellationToken ct)
    {
        if (request.BatteryPct is not null)
            cart.BatteryPct = request.BatteryPct;

        if (request.SwVersion is not null)
            cart.SwVersion = request.SwVersion;

        // فحص ما إذا كانت هناك جلسة تسوق نشطة على العربة حالياً
        var activeSession = await sessions.GetActiveByCartIdAsync(cart.Id, ct);

        // تحديث الحالة إذا تم تمريرها صراحة
        if (request.Status is not null)
        {
            cart.Status = request.Status.Value;
        }
        // حماية تلقائية: إذا كانت البطارية حرجة (<= 10) ولم تُحدد الحالة صراحة:
        // إذا كان هناك متسوق يستخدمها حالياً، لا تُعطل العربة ويكمل تسوقه دون انقطاع.
        // تُعطل فقط في حالة عدم وجود جلسة نشطة لمنع أي متسوق جديد من أخذها.
        else if (cart.BatteryPct.HasValue && cart.BatteryPct.Value <= CartFleetRules.LowBatteryThresholdPct)
        {
            if (activeSession is null)
            {
                cart.Status = CartStatus.Disabled;
            }
        }

        var now = UtcNow();
        cart.LastSeenAt = now;

        await cartRepository.UpdateAsync(cart, ct);
        presenceTracker?.MarkOnline(HardwareDeviceKind.Cart, cart.Id);
        await PublishCartUpdatedAsync(cart.Id, ct);

        int intervalSeconds;
        if (cart.Status == CartStatus.Disabled || (cart.BatteryPct.HasValue && cart.BatteryPct.Value <= CartFleetRules.AlertBatteryThresholdPct))
        {
            intervalSeconds = CartFleetRules.AlertTelemetryIntervalSeconds; // وضع حرج أو معطلة: فحص كل دقيقة لمتابعة الشحن
        }
        else if (activeSession is not null)
        {
            intervalSeconds = CartFleetRules.ActiveSessionTelemetryIntervalSeconds; // جلسة تسوق نشطة: فحص كل دقيقتين
        }
        else
        {
            intervalSeconds = CartFleetRules.IdleTelemetryIntervalSeconds; // وضع الاستعداد السليم: فحص كل 5 دقائق
        }

        return new CartTelemetryResponse(
            CartId: cart.Id,
            Status: cart.Status.ToString().ToLowerInvariant(),
            BatteryPct: cart.BatteryPct,
            NextReportIntervalSeconds: intervalSeconds,
            AcknowledgedAt: now
        );
    }

    public async Task<IReadOnlyList<CartFleetItemResponse>> GetCartsAsync(CancellationToken cancellationToken = default)
    {
        var now = UtcNow();
        var snapshots = await cartRepository.GetAllFleetSnapshotsAsync(cancellationToken);
        return snapshots.Select(s => CartFleetRules.ToResponse(s, now)).ToList();
    }

    public async Task<CartFleetItemResponse> GetCartSummaryAsync(string cartId, CancellationToken cancellationToken = default)
    {
        var snapshot = await cartRepository.GetFleetSnapshotByIdAsync(cartId, cancellationToken)
            ?? throw new NotFoundException("Cart", cartId);
        return CartFleetRules.ToResponse(snapshot, UtcNow());
    }

    public async Task<CartFleetItemResponse> UpdateCartStatusAsync(
        string cartId, UpdateCartStatusRequest request, CancellationToken cancellationToken = default)
    {
        if (updateStatusValidator is not null)
            await updateStatusValidator.ValidateAndThrowAsync(request, cancellationToken);

        var cart = await cartRepository.GetByIdAsync(cartId, cancellationToken)
            ?? throw new NotFoundException("Cart", cartId);

        cart.Status = request.Status;
        await cartRepository.UpdateAsync(cart, cancellationToken);

        var summary = await GetCartSummaryAsync(cart.Id, cancellationToken);
        await notifications.NotifyCartUpdatedAsync(summary, cancellationToken);
        return summary;
    }

    public async Task<CartDashboardSummaryResponse> GetDashboardSummaryAsync(CancellationToken cancellationToken = default)
    {
        var carts = await GetCartsAsync(cancellationToken);
        var active = carts.Count(c => c.Status == "active");
        var disabled = carts.Count - active;
        var online = carts.Count(c => c.IsOnline);
        var offline = carts.Count - online;
        var inUse = carts.Count(c => c.HasActiveSession);
        var idle = carts.Count - inUse;
        var lowBattery = carts.Count(c => c.IsLowBattery);

        return new CartDashboardSummaryResponse(
            carts.Count, active, disabled, online, offline, inUse, idle, lowBattery);
    }

    public async Task<CheckoutResponseDto> CheckoutSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        var summary = await sessionService.CloseSessionAsync(sessionId, ct: cancellationToken);
        var closedAt = summary.ClosedAt!.Value;
        var receiptHash = $"RECEIPT_{summary.SessionId}_{closedAt.Ticks}";
        await notifications.NotifyCheckoutSuccessAsync(summary.CartId, summary.SessionId, summary.TotalMinor, receiptHash);
        return new CheckoutResponseDto(summary.SessionId, summary.CartId, summary.TotalMinor, receiptHash, closedAt);
    }

    private async Task PublishCartUpdatedAsync(string cartId, CancellationToken ct)
    {
        var snapshot = await cartRepository.GetFleetSnapshotByIdAsync(cartId, ct);
        if (snapshot is not null)
            await notifications.NotifyCartUpdatedAsync(CartFleetRules.ToResponse(snapshot, UtcNow()), ct);
    }
}
