using Microsoft.EntityFrameworkCore;
using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces;
using SARE.Application.DTOs.Shelves;
using SARE.Domain.Cart;
using SARE.Domain.Enums;

namespace SARE.Infrastructure.Persistence.Repositories;

public sealed class ShelfRepository(AppDbContext db) : IShelfRepository
{
    public Task<Shelf?> GetByIdAsync(string shelfId, CancellationToken ct = default) =>
        db.Shelves.FindAsync([shelfId], ct).AsTask();

    public Task<string?> GetTokenHashNoTrackingAsync(string shelfId, CancellationToken ct = default) =>
        db.Shelves.AsNoTracking()
            .Where(s => s.Id == shelfId)
            .Select(s => s.TokenHash)
            .FirstOrDefaultAsync(ct);

    public async Task AddAsync(Shelf shelf, CancellationToken ct = default)
    {
        db.Shelves.Add(shelf);
        await db.SaveChangesAsync(ct);
    }

    public Task SaveChangesAsync(CancellationToken ct = default) => db.SaveChangesAsync(ct);

    public Task<ShelfVariantWeightInfo?> GetVariantWeightAndToleranceAsync(Guid variantId, CancellationToken ct = default) =>
        (from variant in db.ProductVariants.AsNoTracking()
         join product in db.Products.AsNoTracking() on variant.ProductId equals product.Id
         where variant.Id == variantId
         select new ShelfVariantWeightInfo(variant.Id, variant.WeightG, product.WeightTolerancePercent))
        .SingleOrDefaultAsync(ct);

    public Task<ShelfMovement?> GetMovementByEventIdAsync(Guid eventId, CancellationToken ct = default) =>
        db.ShelfMovements.AsNoTracking()
            .Include(movement => movement.Matches)
            .FirstOrDefaultAsync(movement => movement.EventId == eventId, ct);

    public Task<ShelfMovement?> GetMovementByIdForShelfAsync(string shelfId, Guid movementId, CancellationToken ct = default) =>
        db.ShelfMovements
            .Include(movement => movement.Matches)
            .SingleOrDefaultAsync(movement => movement.ShelfId == shelfId && movement.Id == movementId, ct);

    public Task<List<ShelfMovement>> GetMovementsByShelfAsync(
        string shelfId, bool pendingOnly, DateTime? overdueBeforeUtc, int limit, CancellationToken ct = default)
    {
        var query = db.ShelfMovements.AsNoTracking()
            .Include(movement => movement.Matches)
            .Where(movement => movement.ShelfId == shelfId);
        if (pendingOnly || overdueBeforeUtc.HasValue)
            query = query.Where(movement => movement.ResolutionStatus == ShelfMovementStatus.Pending);
        if (overdueBeforeUtc.HasValue)
            query = query.Where(movement => movement.CreatedAt < overdueBeforeUtc.Value);
        return query.OrderByDescending(movement => movement.CreatedAt).ThenBy(movement => movement.Id)
            .Take(limit).ToListAsync(ct);
    }

    public Task<bool> HasOpenAttentionAsync(string shelfId, CancellationToken ct = default) =>
        db.ShelfMovements.AsNoTracking().AnyAsync(
            movement => movement.ShelfId == shelfId && movement.ResolutionStatus == ShelfMovementStatus.RequiresAttention, ct);

    public Task<List<ShelfMovement>> GetOpenPendingPickupsForShelfAsync(
        string shelfId, Guid? variantId = null, int maxCount = 500, CancellationToken ct = default)
    {
        var query = db.ShelfMovements
            .Include(movement => movement.Matches)
            .Where(movement => movement.ShelfId == shelfId
                && movement.MovementType == ShelfMovementType.Pickup
                && movement.ResolutionStatus == ShelfMovementStatus.Pending
                && movement.RemainingQuantity > 0);
        if (variantId.HasValue)
            query = query.Where(movement => movement.VariantId == variantId.Value);
        return query.OrderBy(movement => movement.CreatedAt).ThenBy(movement => movement.Id)
            .Take(Math.Clamp(maxCount, 1, 500))
            .ToListAsync(ct);
    }

    public Task<List<ShelfMovement>> GetOpenPendingPickupsByVariantsAsync(
        IReadOnlyCollection<Guid> variantIds, DateTime sinceUtc, CancellationToken ct = default) =>
        db.ShelfMovements.Include(movement => movement.Matches)
            .Where(movement => variantIds.Contains(movement.VariantId)
                && movement.MovementType == ShelfMovementType.Pickup
                && movement.ResolutionStatus == ShelfMovementStatus.Pending && movement.RemainingQuantity > 0
                && movement.CreatedAt >= sinceUtc)
            .OrderBy(movement => movement.CreatedAt).ThenBy(movement => movement.Id).ToListAsync(ct);

    public Task<List<ShelfMovement>> GetOpenAttentionMovementsForShelfAsync(
        string shelfId, int maxCount = 500, CancellationToken ct = default) =>
        db.ShelfMovements.Where(movement => movement.ShelfId == shelfId
                && movement.ResolutionStatus == ShelfMovementStatus.RequiresAttention)
            .OrderBy(movement => movement.CreatedAt).ThenBy(movement => movement.Id)
            .Take(Math.Clamp(maxCount, 1, 500))
            .ToListAsync(ct);

    public Task<List<ShelfMovement>> GetOverduePendingPickupsForShelfAsync(
        string shelfId, DateTime overdueBeforeUtc, int maxCount = 500, CancellationToken ct = default) =>
        db.ShelfMovements
            .Include(movement => movement.Matches)
            .Where(movement => movement.ShelfId == shelfId
                && movement.MovementType == ShelfMovementType.Pickup
                && movement.ResolutionStatus == ShelfMovementStatus.Pending
                && movement.CreatedAt < overdueBeforeUtc)
            .OrderBy(movement => movement.CreatedAt).ThenBy(movement => movement.Id)
            .Take(Math.Clamp(maxCount, 1, 500))
            .ToListAsync(ct);

    public void AddMovementMatch(ShelfMovementMatch match) => db.ShelfMovementMatches.Add(match);

    public async Task<bool> TrySaveCorrelationChangesAsync(CancellationToken ct = default)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    public async Task<IReadOnlyList<ShelfMovement>> ExpireOverduePickupsAsync(
        DateTime olderThanUtc, DateTime resolvedAtUtc, CancellationToken ct = default)
    {
        var expiredIds = await db.ShelfMovements.AsNoTracking()
            .Where(movement => movement.MovementType == ShelfMovementType.Pickup
                && movement.ResolutionStatus == ShelfMovementStatus.Pending
                && movement.CreatedAt < olderThanUtc)
            .OrderBy(movement => movement.CreatedAt).ThenBy(movement => movement.Id)
            .Select(movement => movement.Id)
            .ToListAsync(ct);
        if (expiredIds.Count == 0) return [];

        var expired = new List<ShelfMovement>(expiredIds.Count);
        foreach (var chunk in expiredIds.Chunk(500))
        {
            var updatedCount = await db.ShelfMovements
                .Where(movement => chunk.Contains(movement.Id)
                    && movement.MovementType == ShelfMovementType.Pickup
                    && movement.ResolutionStatus == ShelfMovementStatus.Pending
                    && movement.CreatedAt < olderThanUtc)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(movement => movement.ResolutionStatus, ShelfMovementStatus.Resolved)
                    .SetProperty(movement => movement.RemainingQuantity, 0)
                    .SetProperty(movement => movement.ReasonCode, "OVERDUE_EXPIRED")
                    .SetProperty(movement => movement.ResolvedAtUtc, resolvedAtUtc), ct);

            if (updatedCount == 0) continue;

            var rows = await db.ShelfMovements.AsNoTracking()
                .Include(movement => movement.Matches)
                .Where(movement => chunk.Contains(movement.Id)
                    && movement.ResolutionStatus == ShelfMovementStatus.Resolved
                    && movement.ReasonCode == "OVERDUE_EXPIRED"
                    && movement.ResolvedAtUtc == resolvedAtUtc)
                .OrderBy(movement => movement.CreatedAt).ThenBy(movement => movement.Id)
                .ToListAsync(ct);
            expired.AddRange(rows);
        }

        return expired;
    }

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

    public async Task<IReadOnlyList<ShelfSummaryProjection>> GetSummaryProjectionsByIdsAsync(
        IReadOnlyCollection<string> shelfIds, DateTime overdueBeforeUtc, CancellationToken ct = default)
    {
        if (shelfIds.Count == 0) return [];
        return await ReadSummariesAsync(
            db.Shelves.AsNoTracking().Where(shelf => shelfIds.Contains(shelf.Id)), overdueBeforeUtc, ct);
    }

    public async Task<(IReadOnlyList<ShelfSummaryProjection> Items, int TotalCount)> GetPagedSummaryProjectionsAsync(
        ShelfQuery query, DateTime onlineAfterUtc, DateTime overdueBeforeUtc, CancellationToken ct = default)
    {
        var shelvesQuery = db.Shelves.AsNoTracking();
        if (query.Status.HasValue)
            shelvesQuery = shelvesQuery.Where(shelf => shelf.Status == query.Status.Value);
        if (query.LowStockOnly == true)
            shelvesQuery = shelvesQuery.Where(shelf =>
                shelf.VariantId.HasValue && shelf.Status == ShelfStatus.Active && shelf.EstimatedQuantity <= shelf.LowStockThreshold);
        else if (query.LowStockOnly == false)
            shelvesQuery = shelvesQuery.Where(shelf =>
                !(shelf.VariantId.HasValue && shelf.Status == ShelfStatus.Active && shelf.EstimatedQuantity <= shelf.LowStockThreshold));
        if (query.OnlineOnly == true)
            shelvesQuery = shelvesQuery.Where(shelf => shelf.LastSeenAt.HasValue && shelf.LastSeenAt.Value >= onlineAfterUtc);
        else if (query.OnlineOnly == false)
            shelvesQuery = shelvesQuery.Where(shelf => !shelf.LastSeenAt.HasValue || shelf.LastSeenAt.Value < onlineAfterUtc);

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim().ToLowerInvariant();
            shelvesQuery = shelvesQuery.Where(shelf =>
                shelf.Id.ToLower().Contains(search)
                || (shelf.Label != null && shelf.Label.ToLower().Contains(search))
                || (shelf.VariantId.HasValue && db.ProductVariants.Any(variant => variant.Id == shelf.VariantId.Value
                    && (variant.Barcode.ToLower().Contains(search) || db.Products.Any(product =>
                        product.Id == variant.ProductId
                        && (product.NameAr.ToLower().Contains(search) || product.NameEn.ToLower().Contains(search)))))));
        }

        var totalCount = await shelvesQuery.CountAsync(ct);
        if (totalCount == 0) return ([], 0);

        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 200);
        var pageQuery = shelvesQuery
            .OrderBy(shelf => shelf.Label)
            .ThenBy(shelf => shelf.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize);

        var items = await ReadSummariesAsync(pageQuery, overdueBeforeUtc, ct);
        return (items, totalCount);
    }

    public async Task<ShelfDashboardProjection> GetDashboardProjectionAsync(
        DateTime onlineAfterUtc, DateTime overdueBeforeUtc, short lowBatteryThresholdPct, CancellationToken ct = default)
    {
        var shelfStats = await db.Shelves.AsNoTracking()
            .GroupBy(_ => 1)
            .Select(group => new
            {
                Total = group.Count(),
                Active = group.Sum(shelf => shelf.Status == ShelfStatus.Active ? 1 : 0),
                Disabled = group.Sum(shelf => shelf.Status == ShelfStatus.Disabled ? 1 : 0),
                Restocking = group.Sum(shelf => shelf.Status == ShelfStatus.Restocking ? 1 : 0),
                Online = group.Sum(shelf => shelf.LastSeenAt != null && shelf.LastSeenAt >= onlineAfterUtc ? 1 : 0),
                LowStock = group.Sum(shelf => shelf.VariantId != null && shelf.Status == ShelfStatus.Active
                    && shelf.EstimatedQuantity <= shelf.LowStockThreshold ? 1 : 0),
                LowBattery = group.Sum(shelf => shelf.BatteryPct != null && shelf.BatteryPct <= lowBatteryThresholdPct ? 1 : 0)
            })
            .FirstOrDefaultAsync(ct);

        var movementStats = await db.ShelfMovements.AsNoTracking()
            .Where(movement => movement.ResolutionStatus == ShelfMovementStatus.Pending
                || movement.ResolutionStatus == ShelfMovementStatus.RequiresAttention)
            .GroupBy(_ => 1)
            .Select(group => new
            {
                PendingUnits = group.Sum(movement => movement.MovementType == ShelfMovementType.Pickup
                    && movement.ResolutionStatus == ShelfMovementStatus.Pending ? movement.RemainingQuantity : 0),
                OverdueUnits = group.Sum(movement => movement.MovementType == ShelfMovementType.Pickup
                    && movement.ResolutionStatus == ShelfMovementStatus.Pending && movement.CreatedAt < overdueBeforeUtc
                    ? movement.RemainingQuantity : 0),
                Attention = group.Sum(movement => movement.ResolutionStatus == ShelfMovementStatus.RequiresAttention ? 1 : 0)
            })
            .FirstOrDefaultAsync(ct);

        return new ShelfDashboardProjection(
            shelfStats?.Total ?? 0,
            shelfStats?.Active ?? 0,
            shelfStats?.Disabled ?? 0,
            shelfStats?.Restocking ?? 0,
            shelfStats?.Online ?? 0,
            shelfStats?.LowStock ?? 0,
            shelfStats?.LowBattery ?? 0,
            movementStats?.PendingUnits ?? 0,
            movementStats?.OverdueUnits ?? 0,
            movementStats?.Attention ?? 0);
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
            orderby shelf.Label, shelf.Id
            select new
            {
                Shelf = shelf,
                Barcode = variant == null ? null : variant.Barcode,
                ProductNameAr = product == null ? null : product.NameAr,
                ProductNameEn = product == null ? null : product.NameEn,
                UnitWeightG = variant == null ? (int?)null : variant.WeightG,
                WeightTolerancePercent = product == null ? null : product.WeightTolerancePercent
            }
        ).ToListAsync(ct);

        if (rows.Count == 0) return [];

        var shelfIds = rows.Select(row => row.Shelf.Id).ToArray();
        var counts = await db.ShelfMovements.AsNoTracking()
            .Where(movement => shelfIds.Contains(movement.ShelfId)
                && (movement.ResolutionStatus == ShelfMovementStatus.Pending
                    || movement.ResolutionStatus == ShelfMovementStatus.RequiresAttention))
            .GroupBy(movement => movement.ShelfId)
            .Select(group => new
            {
                ShelfId = group.Key,
                Pending = group.Sum(movement => movement.MovementType == ShelfMovementType.Pickup
                    && movement.ResolutionStatus == ShelfMovementStatus.Pending ? movement.RemainingQuantity : 0),
                Overdue = group.Sum(movement => movement.MovementType == ShelfMovementType.Pickup
                    && movement.ResolutionStatus == ShelfMovementStatus.Pending && movement.CreatedAt < overdueBeforeUtc
                    ? movement.RemainingQuantity : 0),
                Attention = group.Sum(movement => movement.ResolutionStatus == ShelfMovementStatus.RequiresAttention ? 1 : 0)
            })
            .ToDictionaryAsync(item => item.ShelfId, ct);

        return rows.Select(row =>
        {
            var stats = counts.GetValueOrDefault(row.Shelf.Id);
            return new ShelfSummaryProjection(
                row.Shelf, row.Barcode, row.ProductNameAr, row.ProductNameEn, row.UnitWeightG,
                stats?.Pending ?? 0, stats?.Overdue ?? 0, stats?.Attention ?? 0, row.WeightTolerancePercent);
        }).ToList();
    }
}
