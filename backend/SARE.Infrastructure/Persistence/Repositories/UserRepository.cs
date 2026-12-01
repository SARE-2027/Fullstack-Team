using Microsoft.EntityFrameworkCore;
using SARE.Application.Common.Interfaces;
using SARE.Domain.Users;

namespace SARE.Infrastructure.Persistence.Repositories;

public class UserRepository(AppDbContext db) : IUserRepository
{
    public async Task<User?> GetByNfcUidAsync(string nfcUid, CancellationToken ct = default)
        => await db.Users.FirstOrDefaultAsync(u => u.NfcUid == nfcUid, ct);

    public async Task<User?> GetByIdAsync(Guid userId, CancellationToken ct = default)
        => await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);

    public async Task<Dictionary<Guid, User>> GetByIdsAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct = default)
    {
        if (userIds.Count == 0) return [];
        return await db.Users.AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, ct);
    }
}
