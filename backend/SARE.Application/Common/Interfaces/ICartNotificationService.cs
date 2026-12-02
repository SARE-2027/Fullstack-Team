using SARE.Application.DTOs.Cart;

namespace SARE.Application.Common.Interfaces;

public interface ICartNotificationService
{
    Task NotifySessionUpdatedAsync(CartSummaryResponse session, CancellationToken ct = default);
    Task NotifyCartUpdatedAsync(CartFleetItemResponse cart, CancellationToken ct = default);
    Task NotifyCheckoutSuccessAsync(string cartId, Guid sessionId, int totalPaidMinor, string receiptHash);
    Task RevokeCartConnectionsAsync(string cartId, CancellationToken ct = default) => Task.CompletedTask;
}
