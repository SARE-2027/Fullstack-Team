using SARE.Application.DTOs.Cart;
using SARE.Domain.Cart;

namespace SARE.Application.Common.Interfaces;

public interface ICartRepository
{
    Task<Cart?> GetByIdAsync(string cartId, CancellationToken ct = default);
    Task<string?> GetTokenHashNoTrackingAsync(string cartId, CancellationToken ct = default);
    Task<IReadOnlyList<CartFleetSnapshot>> GetAllFleetSnapshotsAsync(CancellationToken ct = default);
    Task<CartFleetSnapshot?> GetFleetSnapshotByIdAsync(string cartId, CancellationToken ct = default);
    Task<CartDashboardSummaryResponse> GetDashboardSummaryAsync(
        DateTime onlineCutoffUtc,
        short lowBatteryThresholdPct,
        CancellationToken ct = default);
    Task AddAsync(Cart cart, CancellationToken ct = default);
    Task UpdateAsync(Cart cart, CancellationToken ct = default);
}
