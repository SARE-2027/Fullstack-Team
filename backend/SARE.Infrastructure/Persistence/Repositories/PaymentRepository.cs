using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Domain.Enums;
using SARE.Domain.Payments;

namespace SARE.Infrastructure.Persistence.Repositories;

public sealed class PaymentRepository(AppDbContext db) : IPaymentRepository
{
    private readonly Dictionary<Guid, PropertyValues> _preservedOriginalValues = [];
    public Task<List<PaymentMethod>> GetPaymentMethodsAsync(bool enabledOnly, CancellationToken ct = default)
    {
        var query = db.PaymentMethods.AsNoTracking();
        if (enabledOnly)
            query = query.Where(m => m.IsEnabled);

        return query.OrderBy(m => m.SortOrder).ThenBy(m => m.Code).ToListAsync(ct);
    }

    public Task<PaymentMethod?> GetPaymentMethodByCodeAsync(string code, CancellationToken ct = default) =>
        db.PaymentMethods.SingleOrDefaultAsync(m => m.Code == code, ct);

    public async Task AddPaymentMethodAsync(PaymentMethod method, CancellationToken ct = default)
    {
        db.PaymentMethods.Add(method);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (await db.PaymentMethods.AsNoTracking().AnyAsync(m => m.Code == method.Code, ct))
                throw new ConflictException($"Payment method '{method.Code}' already exists.", "PAYMENT_METHOD_EXISTS");
            throw;
        }
    }

    public async Task UpdatePaymentMethodAsync(PaymentMethod method, CancellationToken ct = default)
    {
        db.PaymentMethods.Update(method);
        await db.SaveChangesAsync(ct);
    }

    public Task<PaymentTransaction?> GetTransactionByIdAsync(Guid paymentId, CancellationToken ct = default) =>
        db.PaymentTransactions.SingleOrDefaultAsync(t => t.Id == paymentId, ct);

    public Task<PaymentTransaction?> GetTransactionByIdempotencyKeyAsync(string idempotencyKey, CancellationToken ct = default) =>
        db.PaymentTransactions.SingleOrDefaultAsync(t => t.IdempotencyKey == idempotencyKey, ct);

    public Task<PaymentTransaction?> GetTransactionByReferenceCodeAsync(string referenceCode, CancellationToken ct = default) =>
        db.PaymentTransactions.SingleOrDefaultAsync(t => t.ReferenceCode == referenceCode, ct);

    public Task<PaymentTransaction?> GetTransactionByProviderIdAsync(string providerKey, string providerTransactionId, CancellationToken ct = default) =>
        db.PaymentTransactions.SingleOrDefaultAsync(
            t => t.ProviderKey == providerKey && t.ProviderTransactionId == providerTransactionId, ct);

    public Task<List<PaymentTransaction>> GetTransactionsBySessionIdAsync(Guid sessionId, CancellationToken ct = default) =>
        db.PaymentTransactions
            .Where(t => t.SessionId == sessionId)
            .OrderByDescending(t => t.CreatedAtUtc)
            .ThenByDescending(t => t.Id)
            .ToListAsync(ct);

    public Task<PaymentTransaction?> GetActivePendingForSessionAsync(Guid sessionId, CancellationToken ct = default) =>
        db.PaymentTransactions
            .SingleOrDefaultAsync(t => t.SessionId == sessionId && t.Status == PaymentStatus.Pending, ct);

    public Task<bool> HasSucceededPaymentForSessionAsync(Guid sessionId, CancellationToken ct = default) =>
        db.PaymentTransactions.AsNoTracking()
            .AnyAsync(t => t.SessionId == sessionId && t.Status == PaymentStatus.Succeeded, ct);

    public Task<List<PaymentTransaction>> GetPendingQueueAsync(CancellationToken ct = default) =>
        db.PaymentTransactions
            .Where(t => t.Status == PaymentStatus.Pending)
            .OrderByDescending(t => t.CustomerSubmittedAtUtc.HasValue)
            .ThenBy(t => t.CreatedAtUtc)
            .ToListAsync(ct);

    public Task<List<PaymentTransaction>> GetPendingByProviderAndAmountAsync(string providerKey, int amountMinor, CancellationToken ct = default) =>
        db.PaymentTransactions
            .Where(t => t.ProviderKey == providerKey && t.Status == PaymentStatus.Pending && t.AmountMinor == amountMinor)
            .OrderBy(t => t.CreatedAtUtc)
            .ToListAsync(ct);

    public Task<List<PaymentTransaction>> GetNeedsReviewTransactionsAsync(CancellationToken ct = default) =>
        db.PaymentTransactions.AsNoTracking()
            .Where(t => t.Status == PaymentStatus.NeedsReview)
            .OrderByDescending(t => t.CreatedAtUtc)
            .ToListAsync(ct);

    public async Task AddTransactionAsync(PaymentTransaction transaction, CancellationToken ct = default)
    {
        db.PaymentTransactions.Add(transaction);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (transaction.SessionId.HasValue && await db.PaymentTransactions.AsNoTracking()
                .AnyAsync(t => t.SessionId == transaction.SessionId && t.Status == PaymentStatus.Succeeded, ct))
            {
                throw new ConflictException("Session already has a succeeded payment.", "SESSION_ALREADY_PAID");
            }
            if (transaction.SessionId.HasValue && transaction.Status == PaymentStatus.Pending && await db.PaymentTransactions.AsNoTracking()
                .AnyAsync(t => t.SessionId == transaction.SessionId && t.Status == PaymentStatus.Pending, ct))
            {
                throw new ConflictException("A pending payment already exists for this session.", "PAYMENT_ALREADY_PENDING");
            }
            if (await db.PaymentTransactions.AsNoTracking().AnyAsync(t => t.IdempotencyKey == transaction.IdempotencyKey, ct))
            {
                throw new ConflictException("Duplicate payment request detected.", "IDEMPOTENCY_KEY_REUSED");
            }

            throw;
        }
    }

    public async Task UpdateTransactionAsync(PaymentTransaction transaction, CancellationToken ct = default)
    {
        db.PaymentTransactions.Update(transaction);
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> TryUpdateTransactionAsync(PaymentTransaction transaction, CancellationToken ct = default)
    {
        var entry = db.Entry(transaction);
        if (entry.State == EntityState.Detached)
        {
            if (_preservedOriginalValues.Remove(transaction.Id, out var preservedOriginals))
            {
                AttachWithPreservedOriginals(transaction, preservedOriginals);
            }
            else
            {
                db.PaymentTransactions.Update(transaction);
            }
        }
        else
        {
            db.ChangeTracker.DetectChanges();
        }

        try
        {
            await db.SaveChangesAsync(ct);
            _preservedOriginalValues.Remove(transaction.Id);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.Entry(transaction).State = EntityState.Detached;
            _preservedOriginalValues.Remove(transaction.Id);
            var latest = await db.PaymentTransactions.AsNoTracking().SingleOrDefaultAsync(t => t.Id == transaction.Id, ct);
            if (latest is not null)
            {
                transaction.Status = latest.Status;
                transaction.FailureCode = latest.FailureCode;
                transaction.FailureReason = latest.FailureReason;
                transaction.ReceiptNumber = latest.ReceiptNumber;
                transaction.VerificationSource = latest.VerificationSource;
                transaction.ConfirmedByUserId = latest.ConfirmedByUserId;
                transaction.ExpiresAtUtc = latest.ExpiresAtUtc;
                transaction.UpdatedAtUtc = latest.UpdatedAtUtc;
                transaction.CompletedAtUtc = latest.CompletedAtUtc;
            }
            return false;
        }
    }

    public async Task<bool> TryUpdateTransactionsAsync(IReadOnlyCollection<PaymentTransaction> transactions, CancellationToken ct = default)
    {
        if (transactions.Count == 0) return true;

        foreach (var tx in transactions)
        {
            var entry = db.Entry(tx);
            if (entry.State == EntityState.Detached)
            {
                if (_preservedOriginalValues.Remove(tx.Id, out var preservedOriginals))
                {
                    AttachWithPreservedOriginals(tx, preservedOriginals);
                }
                else
                {
                    db.PaymentTransactions.Update(tx);
                }
            }
        }

        db.ChangeTracker.DetectChanges();

        try
        {
            await db.SaveChangesAsync(ct);
            foreach (var tx in transactions)
            {
                _preservedOriginalValues.Remove(tx.Id);
            }
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            foreach (var tx in transactions)
            {
                var entry = db.Entry(tx);
                if (entry.State != EntityState.Detached)
                {
                    _preservedOriginalValues[tx.Id] = entry.OriginalValues.Clone();
                    entry.State = EntityState.Detached;
                }
            }
            return false;
        }
    }

    private void AttachWithPreservedOriginals(PaymentTransaction transaction, PropertyValues preservedOriginals)
    {
        db.PaymentTransactions.Attach(transaction);
        var entry = db.Entry(transaction);
        entry.OriginalValues.SetValues(preservedOriginals);
        foreach (var prop in entry.Properties)
        {
            if (prop.Metadata.IsPrimaryKey())
                continue;

            if (prop.Metadata.IsConcurrencyToken && prop.Metadata.ValueGenerated != ValueGenerated.Never)
                continue;

            if (!Equals(prop.CurrentValue, prop.OriginalValue))
                prop.IsModified = true;
        }
    }

    public Task<PaymentWebhookEvent?> GetWebhookEventAsync(string providerKey, string externalEventId, CancellationToken ct = default) =>
        db.PaymentWebhookEvents.AsNoTracking()
            .SingleOrDefaultAsync(e => e.ProviderKey == providerKey && e.ExternalEventId == externalEventId, ct);

    public async Task AddWebhookEventAsync(PaymentWebhookEvent webhookEvent, CancellationToken ct = default)
    {
        db.PaymentWebhookEvents.Add(webhookEvent);
        await db.SaveChangesAsync(ct);
    }
}
