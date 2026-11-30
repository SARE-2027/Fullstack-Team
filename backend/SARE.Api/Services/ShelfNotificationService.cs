using Microsoft.AspNetCore.SignalR;
using SARE.Api.Hubs;
using SARE.Application.Common.Interfaces;
using SARE.Application.DTOs.Shelves;

namespace SARE.Api.Services;

public class ShelfNotificationService(
    IHubContext<ShelfHub> hubContext,
    ILogger<ShelfNotificationService> logger) : IShelfNotificationService
{
    public Task NotifyShelfUpdatedAsync(ShelfSummaryResponse shelf, CancellationToken ct = default) =>
        SendAsync([ShelfHub.ShelfAdminsGroup, ShelfHub.ShelfGroup(shelf.ShelfId)], "ShelfUpdated", shelf, ct);

    public Task NotifyShelfMovementUpdatedAsync(ShelfMovementResponse movement, CancellationToken ct = default) =>
        SendAsync([ShelfHub.ShelfAdminsGroup, ShelfHub.ShelfGroup(movement.ShelfId)], "ShelfMovementUpdated", movement, ct);

    public Task NotifyLowShelfStockAsync(string shelfId, string? label, Guid variantId, int estimatedQuantity, int threshold, CancellationToken ct = default) =>
        SendAsync([ShelfHub.ShelfAdminsGroup], "LowShelfStockWarning",
            new { shelfId, label, variantId, estimatedQuantity, threshold }, ct);

    public Task NotifyShelfAnomalyAsync(string shelfId, string? label, string movementType, int weightDeltaG, string? reasonCode, CancellationToken ct = default) =>
        SendAsync([ShelfHub.ShelfAdminsGroup], "ShelfAnomalyDetected",
            new { shelfId, label, movementType, weightDeltaG, reasonCode }, ct);

    public Task NotifyLowShelfBatteryAsync(string shelfId, short batteryPct, CancellationToken ct = default) =>
        SendAsync([ShelfHub.ShelfAdminsGroup], "LowShelfBatteryWarning", new { shelfId, batteryPct }, ct);

    // الإشعارات best-effort بعد الحفظ؛ فشل الإرسال لا يلغي ما تم حفظه.
    private async Task SendAsync(IReadOnlyList<string> groups, string eventName, object payload, CancellationToken ct)
    {
        try
        {
            await hubContext.Clients.Groups(groups).SendAsync(eventName, payload, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "SignalR notification {EventName} failed for {Groups} after saving.", eventName, string.Join(",", groups));
        }
    }
}
