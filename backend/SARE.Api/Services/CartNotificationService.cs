using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using SARE.Api.Hubs;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Application.DTOs.Cart;
using SARE.Application.DTOs.Payments;

namespace SARE.Api.Services;

public class CartNotificationService(
    IHubContext<CartHub> hubContext,
    ILogger<CartNotificationService> logger,
    CartConnectionRegistry? connectionRegistry = null,
    TimeProvider? timeProvider = null) : ICartNotificationService, IPaymentNotificationService
{
    private DateTime UtcNow() => (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
    public async Task NotifySessionUpdatedAsync(CartSummaryResponse session, CancellationToken ct = default)
    {
        try
        {
            // Admin and cart session groups have separate membership to avoid duplicate updates.
            await hubContext.Clients.Groups([CartHub.SessionAdminsGroup, CartHub.SessionCartGroup(session.CartId)])
                .SendAsync("SessionUpdated", session, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "SessionUpdated notification failed for session {SessionId} after saving.", session.SessionId);
        }
    }

    public async Task NotifyCartUpdatedAsync(CartFleetItemResponse cart, CancellationToken ct = default)
    {
        try
        {
            // Same non-overlapping group pattern as SessionUpdated: admins once + the cart itself once.
            await hubContext.Clients.Groups([CartHub.SessionAdminsGroup, CartHub.SessionCartGroup(cart.CartId)])
                .SendAsync("CartUpdated", cart, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "CartUpdated notification failed for cart {CartId} after saving.", cart.CartId);
        }
    }

    public Task NotifyCheckoutSuccessAsync(string cartId, Guid sessionId, int totalPaidMinor, string receiptHash) =>
        SendAsync($"cart_{cartId}", "CheckoutSuccess", new { cartId, sessionId, totalPaidMinor, receiptHash, timestamp = UtcNow() });

    public async Task RevokeCartConnectionsAsync(string cartId, CancellationToken ct = default)
    {
        if (connectionRegistry is null) return;
        foreach (var connectionId in connectionRegistry.DrainCart(cartId))
        {
            try
            {
                await hubContext.Groups.RemoveFromGroupAsync(connectionId, $"cart_{cartId}", ct);
                await hubContext.Groups.RemoveFromGroupAsync(connectionId, CartHub.SessionCartGroup(cartId), ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to evict revoked SignalR connection {ConnectionId} for cart {CartId}.", connectionId, cartId);
            }
        }
    }

    public Task NotifyCashierPaymentUpdatedAsync(CashierQueueItemResponse item, CancellationToken ct = default) =>
        SendAsync(CartHub.CashierQueueGroup, "CashierPaymentUpdated", item, ct);

    public Task NotifyTransferInboxAlertAsync(TransferInboxAlertDto alert, CancellationToken ct = default) =>
        SendAsync(CartHub.CashierQueueGroup, "TransferNotificationReceived", alert, ct);

    private async Task SendAsync(string group, string eventName, object payload, CancellationToken ct = default)
    {
        try
        {
            await hubContext.Clients.Group(group).SendAsync(eventName, payload, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "SignalR notification {EventName} failed for {Group} after saving.", eventName, group);
        }
    }
}
