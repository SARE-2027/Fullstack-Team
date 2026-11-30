using Microsoft.EntityFrameworkCore;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Domain.Payments;

namespace SARE.Infrastructure.Persistence.Repositories;

public sealed class WalletRepository(AppDbContext db) : IWalletRepository
{
    public Task<UserWallet?> GetByUserIdAsync(Guid userId, CancellationToken ct = default) =>
        db.UserWallets.SingleOrDefaultAsync(w => w.UserId == userId, ct);

    public Task<List<WalletLedgerEntry>> GetLedgerEntriesAsync(Guid userId, int limit, CancellationToken ct = default) =>
        db.WalletLedgerEntries.AsNoTracking()
            .Where(e => e.UserId == userId)
            .OrderByDescending(e => e.CreatedAtUtc)
            .ThenByDescending(e => e.Id)
            .Take(limit)
            .ToListAsync(ct);

    public Task<WalletLedgerEntry?> GetLedgerEntryByIdempotencyKeyAsync(string idempotencyKey, CancellationToken ct = default) =>
        db.WalletLedgerEntries.AsNoTracking()
            .SingleOrDefaultAsync(e => e.IdempotencyKey == idempotencyKey, ct);

    public async Task AddWalletAsync(UserWallet wallet, CancellationToken ct = default)
    {
        db.UserWallets.Add(wallet);
        await db.SaveChangesAsync(ct);
    }

    public async Task UpdateWalletAsync(UserWallet wallet, CancellationToken ct = default)
    {
        db.UserWallets.Update(wallet);
        await db.SaveChangesAsync(ct);
    }

    public async Task AddLedgerEntryAsync(WalletLedgerEntry entry, CancellationToken ct = default)
    {
        db.WalletLedgerEntries.Add(entry);
        await db.SaveChangesAsync(ct);
    }
}
