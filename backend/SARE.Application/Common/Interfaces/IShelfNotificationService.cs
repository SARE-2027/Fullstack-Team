using SARE.Application.DTOs.Shelves;

namespace SARE.Application.Common.Interfaces;

public interface IShelfNotificationService
{
    Task NotifyShelfUpdatedAsync(ShelfSummaryResponse shelf, CancellationToken ct = default);
    Task NotifyShelfMovementUpdatedAsync(ShelfMovementResponse movement, CancellationToken ct = default);
    Task NotifyLowShelfStockAsync(string shelfId, string? label, Guid variantId, int estimatedQuantity, int threshold, CancellationToken ct = default);
    Task NotifyShelfAnomalyAsync(string shelfId, string? label, string movementType, int weightDeltaG, string? reasonCode, CancellationToken ct = default);
    Task NotifyLowShelfBatteryAsync(string shelfId, short batteryPct, CancellationToken ct = default);
    Task RevokeShelfConnectionsAsync(string shelfId, CancellationToken ct = default) => Task.CompletedTask;
}
