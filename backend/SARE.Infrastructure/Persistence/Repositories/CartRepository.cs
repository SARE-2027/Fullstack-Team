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
