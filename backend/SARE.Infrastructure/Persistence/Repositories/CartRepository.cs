using Microsoft.EntityFrameworkCore;
using SARE.Application.Common.Interfaces;
using SARE.Application.DTOs.Cart;
using SARE.Domain.Cart;
using SARE.Domain.Enums;

namespace SARE.Infrastructure.Persistence.Repositories;

public class CartRepository(AppDbContext db) : ICartRepository
{
    public async Task<Cart?> GetByIdAsync(string cartId, CancellationToken ct = default)
        => await db.Carts.FirstOrDefaultAsync(c => c.Id == cartId, ct);

    public Task<string?> GetTokenHashNoTrackingAsync(string cartId, CancellationToken ct = default) =>
        db.Carts.AsNoTracking()
            .Where(c => c.Id == cartId)
            .Select(c => c.TokenHash)
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<CartFleetSnapshot>> GetAllFleetSnapshotsAsync(CancellationToken ct = default)
    {
        var carts = await db.Carts.AsNoTracking().ToListAsync(ct);
        var openSessions = await db.Sessions
            .AsNoTracking()
            .Where(s => s.Status == SessionStatus.Open)
            .Select(s => new { s.CartId, s.Id, s.StartedAt })
            .ToListAsync(ct);

        var activeByCart = openSessions
            .GroupBy(s => s.CartId, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(s => s.StartedAt).First().Id,
                StringComparer.Ordinal);

        return carts
            .OrderByDescending(c => c.LastSeenAt ?? DateTime.MinValue)
            .ThenBy(c => c.Id, StringComparer.Ordinal)
            .Select(cart => new CartFleetSnapshot(
                cart.Id,
                cart.Status,
                cart.BatteryPct,
                cart.SwVersion,
                cart.LastSeenAt,
                activeByCart.TryGetValue(cart.Id, out var sessionId) ? sessionId : null))
            .ToList();
    }

    public async Task<CartFleetSnapshot?> GetFleetSnapshotByIdAsync(string cartId, CancellationToken ct = default)
    {
        var cart = await db.Carts.AsNoTracking().FirstOrDefaultAsync(c => c.Id == cartId, ct);
        if (cart is null) return null;

        var activeSessionId = await db.Sessions
            .AsNoTracking()
            .Where(s => s.CartId == cartId && s.Status == SessionStatus.Open)
            .OrderByDescending(s => s.StartedAt)
            .Select(s => (Guid?)s.Id)
            .FirstOrDefaultAsync(ct);

        return new CartFleetSnapshot(
            cart.Id,
            cart.Status,
            cart.BatteryPct,
            cart.SwVersion,
            cart.LastSeenAt,
            activeSessionId);
    }

    public async Task<CartDashboardSummaryResponse> GetDashboardSummaryAsync(
        DateTime onlineCutoffUtc,
        short lowBatteryThresholdPct,
        CancellationToken ct = default)
    {
        var stats = await db.Carts
            .AsNoTracking()
            .GroupBy(_ => 1)
            .Select(group => new
            {
                Total = group.Count(),
                Active = group.Sum(c => c.Status == CartStatus.Active ? 1 : 0),
                Online = group.Sum(c => c.LastSeenAt.HasValue && c.LastSeenAt.Value >= onlineCutoffUtc ? 1 : 0),
                LowBattery = group.Sum(c => c.BatteryPct.HasValue && c.BatteryPct.Value <= lowBatteryThresholdPct ? 1 : 0)
            })
            .FirstOrDefaultAsync(ct);

        var total = stats?.Total ?? 0;
        if (total == 0)
            return new CartDashboardSummaryResponse(0, 0, 0, 0, 0, 0, 0, 0);

        var inUse = await db.Sessions
            .AsNoTracking()
            .Where(s => s.Status == SessionStatus.Open)
            .Select(s => s.CartId)
            .Distinct()
            .CountAsync(ct);

        var active = stats!.Active;
        var online = stats.Online;
        return new CartDashboardSummaryResponse(
            Total: total,
            Active: active,
            Disabled: total - active,
            Online: online,
            Offline: total - online,
            InUse: inUse,
            Idle: Math.Max(0, total - inUse),
            LowBattery: stats.LowBattery);
    }

    public async Task AddAsync(Cart cart, CancellationToken ct = default)
    {
        db.Carts.Add(cart);
        await db.SaveChangesAsync(ct);
    }

    public async Task UpdateAsync(Cart cart, CancellationToken ct = default)
    {
        db.Carts.Update(cart);
        await db.SaveChangesAsync(ct);
    }
}
