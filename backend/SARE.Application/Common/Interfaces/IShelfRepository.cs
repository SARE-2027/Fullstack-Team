using SARE.Application.DTOs.Shelves;
using SARE.Domain.Cart;

namespace SARE.Application.Common.Interfaces;

public sealed record ShelfVariantWeightInfo(Guid VariantId, int WeightG, decimal? TolerancePercent);

public sealed record ShelfSummaryProjection(
    Shelf Shelf, string? Barcode, string? ProductNameAr, string? ProductNameEn, int? UnitWeightG,
    int PendingPickupCount, int OverduePickupCount, int OpenAttentionCount, decimal? WeightTolerancePercent = null);

public sealed record ShelfDashboardProjection(
    int Total, int Active, int Disabled, int Restocking, int Online, int LowStock, int LowBattery,
    int PendingPickupUnits, int OverduePickupUnits, int OpenAttentionMovements);

public interface IShelfRepository
{
    Task<Shelf?> GetByIdAsync(string shelfId, CancellationToken ct = default);
    Task<string?> GetTokenHashNoTrackingAsync(string shelfId, CancellationToken ct = default);
    Task AddAsync(Shelf shelf, CancellationToken ct = default);
    Task SaveChangesAsync(CancellationToken ct = default);
    Task<ShelfVariantWeightInfo?> GetVariantWeightAndToleranceAsync(Guid variantId, CancellationToken ct = default);
    Task<ShelfMovement?> GetMovementByEventIdAsync(Guid eventId, CancellationToken ct = default);
    Task<ShelfMovement?> GetMovementByIdForShelfAsync(string shelfId, Guid movementId, CancellationToken ct = default);
    Task<List<ShelfMovement>> GetMovementsByShelfAsync(
        string shelfId, bool pendingOnly, DateTime? overdueBeforeUtc, int limit, CancellationToken ct = default);
    Task<bool> HasOpenAttentionAsync(string shelfId, CancellationToken ct = default);
    Task<List<ShelfMovement>> GetOpenPendingPickupsForShelfAsync(
        string shelfId, Guid? variantId = null, int maxCount = 500, CancellationToken ct = default);
    Task<List<ShelfMovement>> GetOpenPendingPickupsByVariantsAsync(
        IReadOnlyCollection<Guid> variantIds, DateTime sinceUtc, CancellationToken ct = default);
    Task<List<ShelfMovement>> GetOpenAttentionMovementsForShelfAsync(
        string shelfId, int maxCount = 500, CancellationToken ct = default);
    Task<List<ShelfMovement>> GetOverduePendingPickupsForShelfAsync(
        string shelfId, DateTime overdueBeforeUtc, int maxCount = 500, CancellationToken ct = default);
    void AddMovementMatch(ShelfMovementMatch match);
    Task<bool> TrySaveCorrelationChangesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<ShelfMovement>> ExpireOverduePickupsAsync(DateTime olderThanUtc, DateTime resolvedAtUtc, CancellationToken ct = default);
    // false = نفس eventId سبق حفظه (replay)، وأي تعارض آخر يرمي ConflictException.
    Task<bool> TrySaveMovementAsync(Shelf shelf, ShelfMovement movement, CancellationToken ct = default);
    Task<ShelfSummaryProjection?> GetSummaryProjectionAsync(string shelfId, DateTime overdueBeforeUtc, CancellationToken ct = default);
    Task<IReadOnlyList<ShelfSummaryProjection>> GetSummaryProjectionsByIdsAsync(
        IReadOnlyCollection<string> shelfIds, DateTime overdueBeforeUtc, CancellationToken ct = default);
    Task<(IReadOnlyList<ShelfSummaryProjection> Items, int TotalCount)> GetPagedSummaryProjectionsAsync(
        ShelfQuery query, DateTime onlineAfterUtc, DateTime overdueBeforeUtc, CancellationToken ct = default);
    Task<ShelfDashboardProjection> GetDashboardProjectionAsync(
        DateTime onlineAfterUtc, DateTime overdueBeforeUtc, short lowBatteryThresholdPct, CancellationToken ct = default);
}
