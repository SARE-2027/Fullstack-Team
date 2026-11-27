using SARE.Domain.Cart;

namespace SARE.Application.Common.Interfaces;

public sealed record ShelfSummaryProjection(
    Shelf Shelf, string? Barcode, string? ProductNameAr, string? ProductNameEn, int? UnitWeightG,
    int PendingPickupCount, int OverduePickupCount, int OpenAttentionCount);

public sealed record ShelfDashboardProjection(
    int Total, int Active, int Disabled, int Restocking, int Online, int LowStock, int LowBattery,
    int PendingPickupUnits, int OverduePickupUnits, int OpenAttentionMovements);

public interface IShelfRepository
{
    Task<Shelf?> GetByIdAsync(string shelfId, CancellationToken ct = default);
    Task AddAsync(Shelf shelf, CancellationToken ct = default);
    Task SaveChangesAsync(CancellationToken ct = default);
    Task<ShelfMovement?> GetMovementByEventIdAsync(Guid eventId, CancellationToken ct = default);
    Task<List<ShelfMovement>> GetMovementsByShelfAsync(
        string shelfId, bool pendingOnly, DateTime? overdueBeforeUtc, int limit, CancellationToken ct = default);
    Task<List<ShelfMovement>> GetOpenPendingPickupsForShelfAsync(string shelfId, CancellationToken ct = default);
    Task<List<ShelfMovement>> GetOpenPendingPickupsByVariantsAsync(
        IReadOnlyCollection<Guid> variantIds, DateTime sinceUtc, CancellationToken ct = default);
    Task<List<ShelfMovement>> GetOpenAttentionMovementsForShelfAsync(string shelfId, CancellationToken ct = default);
    // false = نفس eventId سبق حفظه (replay)، وأي تعارض آخر يرمي ConflictException.
    Task<bool> TrySaveMovementAsync(Shelf shelf, ShelfMovement movement, CancellationToken ct = default);
    Task<ShelfSummaryProjection?> GetSummaryProjectionAsync(string shelfId, DateTime overdueBeforeUtc, CancellationToken ct = default);
    Task<IReadOnlyList<ShelfSummaryProjection>> GetAllSummaryProjectionsAsync(DateTime overdueBeforeUtc, CancellationToken ct = default);
    Task<ShelfDashboardProjection> GetDashboardProjectionAsync(DateTime onlineAfterUtc, DateTime overdueBeforeUtc, CancellationToken ct = default);
}
