using Microsoft.EntityFrameworkCore;
using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces;
using SARE.Domain.Cart;
using SARE.Domain.Enums;

namespace SARE.Infrastructure.Persistence.Repositories;

public sealed class ShelfRepository(AppDbContext db) : IShelfRepository
{
    public Task<Shelf?> GetByIdAsync(string shelfId, CancellationToken ct = default) =>
        db.Shelves.FindAsync([shelfId], ct).AsTask();

    public async Task AddAsync(Shelf shelf, CancellationToken ct = default)
    {
        db.Shelves.Add(shelf);
        await db.SaveChangesAsync(ct);
    }

    public Task SaveChangesAsync(CancellationToken ct = default) => db.SaveChangesAsync(ct);

    public Task<ShelfMovement?> GetMovementByEventIdAsync(Guid eventId, CancellationToken ct = default) =>
        db.ShelfMovements.AsNoTracking().FirstOrDefaultAsync(movement => movement.EventId == eventId, ct);

    public Task<List<ShelfMovement>> GetMovementsByShelfAsync(
        string shelfId, bool pendingOnly, DateTime? overdueBeforeUtc, int limit, CancellationToken ct = default)
    {
        var query = db.ShelfMovements.AsNoTracking().Where(movement => movement.ShelfId == shelfId);
        if (pendingOnly || overdueBeforeUtc.HasValue)
            query = query.Where(movement => movement.ResolutionStatus == ShelfMovementStatus.Pending);
        if (overdueBeforeUtc.HasValue)
            query = query.Where(movement => movement.CreatedAt < overdueBeforeUtc.Value);
        return query.OrderByDescending(movement => movement.CreatedAt).ThenBy(movement => movement.Id)
            .Take(limit).ToListAsync(ct);
    }

    public Task<List<ShelfMovement>> GetOpenPendingPickupsForShelfAsync(string shelfId, CancellationToken ct = default) =>
        db.ShelfMovements.Where(movement => movement.ShelfId == shelfId
                && movement.MovementType == ShelfMovementType.Pickup
                && movement.ResolutionStatus == ShelfMovementStatus.Pending && movement.RemainingQuantity > 0)
            .OrderBy(movement => movement.CreatedAt).ThenBy(movement => movement.Id).ToListAsync(ct);

    public Task<List<ShelfMovement>> GetOpenPendingPickupsByVariantsAsync(
        IReadOnlyCollection<Guid> variantIds, DateTime sinceUtc, CancellationToken ct = default) =>
        db.ShelfMovements.Where(movement => variantIds.Contains(movement.VariantId)
                && movement.MovementType == ShelfMovementType.Pickup
                && movement.ResolutionStatus == ShelfMovementStatus.Pending && movement.RemainingQuantity > 0
                && movement.CreatedAt >= sinceUtc)
            .OrderBy(movement => movement.CreatedAt).ThenBy(movement => movement.Id).ToListAsync(ct);

    public Task<List<ShelfMovement>> GetOpenAttentionMovementsForShelfAsync(string shelfId, CancellationToken ct = default) =>
        db.ShelfMovements.Where(movement => movement.ShelfId == shelfId
                && movement.ResolutionStatus == ShelfMovementStatus.RequiresAttention)
            .OrderBy(movement => movement.CreatedAt).ThenBy(movement => movement.Id).ToListAsync(ct);

    public async Task<bool> TrySaveMovementAsync(Shelf shelf, ShelfMovement movement, CancellationToken ct = default)
    {
        db.ShelfMovements.Add(movement);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException exception)
        {
            db.ChangeTracker.Clear();
            if (await db.ShelfMovements.AnyAsync(x => x.EventId == movement.EventId, ct)) return false;
            if (exception is DbUpdateConcurrencyException || await db.ShelfMovements.AnyAsync(
                x => x.ShelfId == movement.ShelfId && x.Sequence == movement.Sequence, ct))
                throw new ConflictException("Shelf changed concurrently. Rejoin and retry the same eventId.");
            throw;
        }
    }

    public async Task<ShelfSummaryProjection?> GetSummaryProjectionAsync(
        string shelfId, DateTime overdueBeforeUtc, CancellationToken ct = default) =>
        (await ReadSummariesAsync(db.Shelves.AsNoTracking().Where(shelf => shelf.Id == shelfId), overdueBeforeUtc, ct))
        .SingleOrDefault();

    public async Task<IReadOnlyList<ShelfSummaryProjection>> GetAllSummaryProjectionsAsync(
        DateTime overdueBeforeUtc, CancellationToken ct = default) =>
        await ReadSummariesAsync(
            db.Shelves.AsNoTracking().OrderBy(shelf => shelf.Label).ThenBy(shelf => shelf.Id), overdueBeforeUtc, ct);

    public async Task<ShelfDashboardProjection> GetDashboardProjectionAsync(
        DateTime onlineAfterUtc, DateTime overdueBeforeUtc, CancellationToken ct = default)
    {
        var shelves = await db.Shelves.AsNoTracking().Select(shelf => new
        {
            shelf.Status, shelf.LastSeenAt, shelf.BatteryPct, shelf.VariantId,
            shelf.EstimatedQuantity, shelf.LowStockThreshold
        }).ToListAsync(ct);
        var pending = db.ShelfMovements.AsNoTracking().Where(movement =>
            movement.MovementType == ShelfMovementType.Pickup && movement.ResolutionStatus == ShelfMovementStatus.Pending);
        var pendingUnits = await pending.SumAsync(movement => (int?)movement.RemainingQuantity, ct) ?? 0;
        var overdueUnits = await pending.Where(movement => movement.CreatedAt < overdueBeforeUtc)
            .SumAsync(movement => (int?)movement.RemainingQuantity, ct) ?? 0;
        var attention = await db.ShelfMovements.CountAsync(
            movement => movement.ResolutionStatus == ShelfMovementStatus.RequiresAttention, ct);

        return new ShelfDashboardProjection(
            shelves.Count,
            shelves.Count(shelf => shelf.Status == ShelfStatus.Active),
            shelves.Count(shelf => shelf.Status == ShelfStatus.Disabled),
            shelves.Count(shelf => shelf.Status == ShelfStatus.Restocking),
            shelves.Count(shelf => shelf.LastSeenAt.HasValue && shelf.LastSeenAt.Value >= onlineAfterUtc),
            shelves.Count(shelf => shelf.VariantId.HasValue && shelf.Status == ShelfStatus.Active
                && shelf.EstimatedQuantity <= shelf.LowStockThreshold),
            shelves.Count(shelf => shelf.BatteryPct.HasValue && shelf.BatteryPct.Value <= 10),
            pendingUnits, overdueUnits, attention);
    }

    private async Task<List<ShelfSummaryProjection>> ReadSummariesAsync(
        IQueryable<Shelf> shelvesQuery, DateTime overdueBeforeUtc, CancellationToken ct)
    {
        var rows = await (
            from shelf in shelvesQuery
            join variant in db.ProductVariants.AsNoTracking() on shelf.VariantId equals (Guid?)variant.Id into variants
            from variant in variants.DefaultIfEmpty()
            join product in db.Products.AsNoTracking()
                on (variant == null ? (Guid?)null : variant.ProductId) equals (Guid?)product.Id into products
            from product in products.DefaultIfEmpty()
            select new
            {
                Shelf = shelf,
                Barcode = variant == null ? null : variant.Barcode,
                ProductNameAr = product == null ? null : product.NameAr,
                ProductNameEn = product == null ? null : product.NameEn,
                UnitWeightG = variant == null ? (int?)null : variant.WeightG,
                Pending = db.ShelfMovements.Where(movement => movement.ShelfId == shelf.Id
                    && movement.MovementType == ShelfMovementType.Pickup
                    && movement.ResolutionStatus == ShelfMovementStatus.Pending)
                    .Sum(movement => (int?)movement.RemainingQuantity) ?? 0,
                Overdue = db.ShelfMovements.Where(movement => movement.ShelfId == shelf.Id
                    && movement.MovementType == ShelfMovementType.Pickup
                    && movement.ResolutionStatus == ShelfMovementStatus.Pending
                    && movement.CreatedAt < overdueBeforeUtc)
                    .Sum(movement => (int?)movement.RemainingQuantity) ?? 0,
                Attention = db.ShelfMovements.Count(movement => movement.ShelfId == shelf.Id
                    && movement.ResolutionStatus == ShelfMovementStatus.RequiresAttention)
            }
        ).ToListAsync(ct);

        return rows.Select(row => new ShelfSummaryProjection(
            row.Shelf, row.Barcode, row.ProductNameAr, row.ProductNameEn, row.UnitWeightG,
            row.Pending, row.Overdue, row.Attention)).ToList();
    }
}
