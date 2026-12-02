using Microsoft.EntityFrameworkCore;
using SARE.Application.Common.DTOs;
using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces;
using SARE.Application.DTOs.Cart;
using SARE.Domain.Cart;
using SARE.Domain.Enums;
using SARE.Application.Services;
using SARE.Application.Services.Payments;

namespace SARE.Infrastructure.Persistence.Repositories;

public class SessionRepository(AppDbContext db, TimeProvider? timeProvider = null) : ISessionRepository
{
    private DateTime UtcNow() => (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    public async Task<PagedResponse<CartSummaryResponse>> GetPagedSummariesAsync(
        SessionQuery query,
        CancellationToken ct = default)
    {
        var filtered = db.Sessions.AsNoTracking();

        if (query.Status.HasValue)
            filtered = filtered.Where(session => session.Status == query.Status.Value);

        if (!string.IsNullOrWhiteSpace(query.CartId))
        {
            var cartId = query.CartId.Trim();
            filtered = filtered.Where(session => session.CartId == cartId);
        }

        if (query.BasketState.HasValue)
            filtered = filtered.Where(session => session.BasketState == query.BasketState.Value);

        var totalCount = await filtered.CountAsync(ct);
        if (totalCount == 0)
            return new PagedResponse<CartSummaryResponse>([], 0, query.Page, query.PageSize);

        var skip = (query.Page - 1) * query.PageSize;
        if (skip >= totalCount)
            return new PagedResponse<CartSummaryResponse>([], totalCount, query.Page, query.PageSize);

        var pageSessions = filtered
            .OrderBy(session => session.Status == SessionStatus.Open ? 0 : 1)
            .ThenByDescending(session => session.StartedAt)
            .ThenBy(session => session.Id)
            .Skip(skip)
            .Take(query.PageSize);

        var items = await ReadSummariesAsync(pageSessions, ct);
        return new PagedResponse<CartSummaryResponse>(items, totalCount, query.Page, query.PageSize);
    }

    public async Task<CartSummaryResponse?> GetSummaryAsync(Guid sessionId, CancellationToken ct = default)
    {
        var sessions = db.Sessions.AsNoTracking()
            .Where(session => session.Id == sessionId);
        var summaries = await ReadSummariesAsync(sessions, ct);
        return summaries.SingleOrDefault();
    }

    public async Task<CartSummaryResponse?> GetActiveSummaryByCartIdAsync(string cartId, CancellationToken ct = default)
    {
        var sessions = db.Sessions.AsNoTracking()
            .Where(session => session.CartId == cartId && session.Status == SessionStatus.Open);
        return (await ReadSummariesAsync(sessions, ct)).SingleOrDefault();
    }

    private async Task<List<CartSummaryResponse>> ReadSummariesAsync(IQueryable<Session> sessions, CancellationToken ct)
    {
        // Split query prevents Cartesian explosion across active items, audit drafts, and pending movements.
        var rows = await (
            from session in sessions
            join user in db.Users on session.UserId equals (Guid?)user.Id into sessionUsers
            from user in sessionUsers.DefaultIfEmpty()
            orderby session.Status == SessionStatus.Open ? 0 : 1, session.StartedAt descending, session.Id
            select new
            {
                Session = session,
                UserName = user == null ? null : user.Name,
                Items = (
                    from item in db.SessionItems
                    where item.SessionId == session.Id && item.RemovedAt == null
                    join variant in db.ProductVariants on item.VariantId equals variant.Id
                    join product in db.Products on variant.ProductId equals product.Id
                    orderby item.AddedAt, item.Id
                    select new { Unit = item, ProductId = product.Id, product.NameAr, product.NameEn, product.ImageUrl }
                ).ToList(),
                Audit = db.CartBasketAudits.Where(audit => audit.SessionId == session.Id && audit.CompletedAtUtc == null)
                    .Select(audit => new CartAuditResponse(audit.Id, audit.StartedByUserId, audit.StartedAtUtc,
                        audit.LastStableWeightG,
                        (from draft in db.CartBasketAuditItems
                         where draft.AuditId == audit.Id && !draft.IsRemoved
                         join variant in db.ProductVariants on draft.VariantId equals variant.Id
                         join product in db.Products on variant.ProductId equals product.Id
                         orderby draft.ScannedAtUtc, draft.Id
                         select new CartAuditItemResponse(draft.Id, draft.VariantId, draft.Barcode,
                             product.NameAr, product.NameEn, draft.UnitPriceMinor, draft.ExpectedWeightG,
                             draft.WeightTolerancePercent)).ToList())).FirstOrDefault(),
                Pending = db.CartMovements.Where(movement => movement.SessionId == session.Id
                    && movement.Status == CartMovementStatus.NeedsConfirmation)
                    .OrderBy(movement => movement.Sequence)
                    .Select(movement => new { Movement = movement, Details = movement.Items.OrderBy(item => item.Position).ToList() }).ToList(),
                LatestPayment = db.PaymentTransactions
                    .Where(payment => payment.SessionId == session.Id)
                    .OrderByDescending(payment => payment.CreatedAtUtc)
                    .ThenByDescending(payment => payment.Id)
                    .FirstOrDefault()
            }
        ).AsSplitQuery().ToListAsync(ct);

        var now = UtcNow();
        return rows.Select(row =>
        {
            var items = row.Items.Select(entry => new SessionItemDto(entry.Unit.Id, entry.Unit.VariantId,
                entry.ProductId, entry.Unit.Barcode, entry.NameAr, entry.NameEn, entry.ImageUrl,
                entry.Unit.UnitPriceMinor, entry.Unit.ExpectedWeightG, entry.Unit.Source, entry.Unit.AddedAt)
            {
                BasketPresence = entry.Unit.BasketPresence, RemovalRequestedAt = entry.Unit.RemovalRequestedAt,
                WeightTolerancePercent = entry.Unit.WeightTolerancePercent
            }).ToList();
            foreach (var entry in row.Pending) entry.Movement.Items = entry.Details;
            var head = CartExitQueue.First(row.Pending.Select(entry => entry.Movement));
            var lastPayment = row.LatestPayment is null ? null : PaymentService.ToSessionSummaryDto(row.LatestPayment);
            var activePayment = row.LatestPayment is { Status: PaymentStatus.Pending } pendingTx
                && (!pendingTx.ExpiresAtUtc.HasValue || pendingTx.ExpiresAtUtc.Value > now)
                ? lastPayment
                : null;
            return new CartSummaryResponse(
                SessionId: row.Session.Id,
                CartId: row.Session.CartId,
                UserId: row.Session.UserId,
                UserName: row.UserName,
                Status: row.Session.Status.ToString().ToLowerInvariant(),
                TotalMinor: row.Session.TotalMinor,
                ItemsCount: row.Items.Count,
                StartedAt: row.Session.StartedAt,
                Items: items)
            {
                UpdatedAt = row.Session.LastActivityAt,
                ClosedAt = row.Session.ClosedAt,
                ClosedByUserId = row.Session.ClosedBy,
                LastMovementSequence = row.Session.LastMovementSequence,
                BasketWeightG = row.Session.BasketWeightG,
                PendingWeightG = row.Session.PendingWeightG,
                PendingWeightUncertaintyG = row.Session.PendingWeightUncertaintyG,
                StaffRequestedAt = row.Session.StaffRequestedAt,
                StaffRequestReason = row.Session.StaffRequestReason,
                Audit = row.Audit,
                BasketState = row.Session.BasketState,
                ExitChoices = row.Session.BasketState != BasketState.Pending || head is null ? []
                    : CartExitQueue.Find(row.Items.Select(entry => entry.Unit), head,
                        row.Pending.Select(entry => entry.Movement)).Choices,
                PendingMovements = row.Pending.Select(entry => CartMovementService.ToResponse(entry.Movement)).ToList(),
                ActivePayment = activePayment,
                LastPayment = lastPayment,
                CloseReason = row.Session.CloseReason switch
                {
                    SARE.Domain.Enums.CloseReason.Paid => "paid",
                    SARE.Domain.Enums.CloseReason.StaffClosed => "staff_closed",
                    SARE.Domain.Enums.CloseReason.Abandoned => "abandoned",
                    _ => null
                }
            };
        }).ToList();
    }

    public async Task<Session?> GetActiveByCartIdAsync(string cartId, CancellationToken ct = default)
        => await db.Sessions
            .FirstOrDefaultAsync(s => s.CartId == cartId && s.Status == SessionStatus.Open, ct);

    public async Task<Session?> GetByIdAsync(Guid sessionId, CancellationToken ct = default)
        => await db.Sessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct);

    public async Task<Dictionary<Guid, Session>> GetByIdsAsync(IReadOnlyCollection<Guid> sessionIds, CancellationToken ct = default)
    {
        if (sessionIds.Count == 0) return [];
        return await db.Sessions.AsNoTracking()
            .Where(s => sessionIds.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, ct);
    }

    public async Task<int> GetActiveItemsTotalAsync(Guid sessionId, CancellationToken ct = default)
    {
        return await db.SessionItems
            .Where(item => item.SessionId == sessionId && item.RemovedAt == null)
            .SumAsync(item => (int?)item.UnitPriceMinor, ct) ?? 0;
    }

    public async Task<IReadOnlyList<(int? ExpectedWeightG, decimal WeightTolerancePercent)>> GetInsideWeightSnapshotsAsync(
        Guid sessionId, CancellationToken ct = default)
    {
        var items = await db.SessionItems.AsNoTracking()
            .Where(item => item.SessionId == sessionId
                && item.RemovedAt == null
                && item.BasketPresence == BasketPresence.Inside)
            .Select(item => new { item.ExpectedWeightG, item.WeightTolerancePercent })
            .ToListAsync(ct);

        return items.Select(item => (item.ExpectedWeightG, item.WeightTolerancePercent)).ToList();
    }

    public async Task<bool> HasPendingChangesAsync(Guid sessionId, CancellationToken ct = default) =>
        await db.Sessions.AnyAsync(session => session.Id == sessionId
            && (session.BasketState != BasketState.Verified || session.PendingWeightG != 0), ct)
        || await db.CartMovements.AnyAsync(x => x.SessionId == sessionId
            && x.Status == CartMovementStatus.NeedsConfirmation, ct)
        || await db.SessionItems.AnyAsync(x => x.SessionId == sessionId && x.RemovedAt == null
            && (x.RemovalRequestedAt != null || x.BasketPresence == BasketPresence.Inside && x.ExpectedWeightG == null), ct);

    public async Task AddAsync(Session session, CancellationToken ct = default)
    {
        await db.Sessions.AddAsync(session, ct);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (session.Status == SessionStatus.Open && await db.Sessions.AsNoTracking()
                .AnyAsync(existing => existing.CartId == session.CartId && existing.Status == SessionStatus.Open, ct))
            {
                throw new ConflictException($"Cart '{session.CartId}' already has an active session.");
            }
            throw;
        }
    }

    public async Task UpdateAsync(Session session, CancellationToken ct = default)
    {
        db.Sessions.Update(session);
        await db.SaveChangesAsync(ct);
    }

}
