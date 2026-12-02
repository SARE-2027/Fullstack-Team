using SARE.Application.Common.DTOs;
using SARE.Application.DTOs.Cart;
using SARE.Domain.Cart;

namespace SARE.Application.Common.Interfaces;

public interface ISessionRepository
{
    Task<PagedResponse<CartSummaryResponse>> GetPagedSummariesAsync(SessionQuery query, CancellationToken ct = default);
    Task<CartSummaryResponse?> GetSummaryAsync(Guid sessionId, CancellationToken ct = default);
    Task<CartSummaryResponse?> GetActiveSummaryByCartIdAsync(string cartId, CancellationToken ct = default);
    Task<Session?> GetActiveByCartIdAsync(string cartId, CancellationToken ct = default);
    Task<Session?> GetByIdAsync(Guid sessionId, CancellationToken ct = default);
    Task<Dictionary<Guid, Session>> GetByIdsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct = default);
    Task<int> GetActiveItemsTotalAsync(Guid sessionId, CancellationToken ct = default);
    Task<IReadOnlyList<(int? ExpectedWeightG, decimal WeightTolerancePercent)>> GetInsideWeightSnapshotsAsync(
        Guid sessionId, CancellationToken ct = default);
    Task<bool> HasPendingChangesAsync(Guid sessionId, CancellationToken ct = default);
    Task AddAsync(Session session, CancellationToken ct = default);
    Task UpdateAsync(Session session, CancellationToken ct = default);
}
