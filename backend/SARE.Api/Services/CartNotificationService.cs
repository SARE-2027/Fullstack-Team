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
    ILogger<CartNotificationService> logger) : ICartNotificationService, IPaymentNotificationService
{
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

    public Task NotifyCheckoutSuccessAsync(string cartId, Guid sessionId, int totalPaidMinor, string receiptHash) =>
        SendAsync($"cart_{cartId}", "CheckoutSuccess", new { cartId, sessionId, totalPaidMinor, receiptHash, timestamp = DateTime.UtcNow });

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

    public Task NotifyLowBatteryAsync(string cartId, short batteryPct, CancellationToken ct = default) =>
        SendAsync($"cart_{cartId}", "LowBatteryWarning", new { CartId = cartId, BatteryPct = batteryPct }, ct);
}
