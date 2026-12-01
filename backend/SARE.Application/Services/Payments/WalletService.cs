using FluentValidation;
using Microsoft.Extensions.Options;
using SARE.Application.Common;
using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Application.DTOs.Payments;
using SARE.Domain.Enums;
using SARE.Domain.Payments;

namespace SARE.Application.Services.Payments;

public sealed class WalletService(
    IWalletRepository wallets,
    IUserRepository users,
    IUnitOfWork uow,
    IOptions<PaymentOptions> options,
    IValidator<AdminWalletTopUpRequest> topUpValidator,
    TimeProvider? timeProvider = null) : IWalletService
{
    public async Task<WalletResponse> GetWalletAsync(Guid userId, int historyLimit = 25, CancellationToken ct = default)
    {
        var user = await users.GetByIdAsync(userId, ct)
            ?? throw new NotFoundException("User", userId);

        var clampedLimit = Math.Clamp(historyLimit, 1, 100);
        var wallet = await wallets.GetByUserIdAsync(user.Id, ct);
        var entries = await wallets.GetLedgerEntriesAsync(user.Id, clampedLimit, ct);

        return new WalletResponse(
            UserId: user.Id,
            BalanceMinor: wallet?.BalanceMinor ?? 0,
            Currency: wallet?.Currency ?? options.Value.DefaultCurrency,
            UpdatedAtUtc: wallet?.UpdatedAtUtc ?? user.CreatedAt,
            RecentEntries: entries.Select(ToEntryResponse).ToList());
    }

    public async Task<WalletResponse> AdminCashTopUpAsync(
        Guid userId,
        AdminWalletTopUpRequest request,
        Guid staffUserId,
        CancellationToken ct = default)
    {
        if (staffUserId == Guid.Empty)
            throw new UnauthorizedException("An identifiable staff user is required.");

        await topUpValidator.ValidateAndThrowAsync(request, ct);
        var idempotencyKey = request.IdempotencyKey.Trim();

        var existing = await wallets.GetLedgerEntryByIdempotencyKeyAsync(idempotencyKey, ct);
        if (existing is not null)
        {
            if (existing.UserId != userId || existing.AmountDeltaMinor != request.AmountMinor
                || existing.EntryType != WalletLedgerEntryType.TopUpCash)
            {
                throw new ConflictException("Idempotency key was already used for another wallet operation.", "IDEMPOTENCY_KEY_REUSED");
            }

            return await GetWalletAsync(userId, ct: ct);
        }

        var user = await users.GetByIdAsync(userId, ct)
            ?? throw new NotFoundException("User", userId);
        if (!user.IsActive)
            throw new BusinessRuleException("Cannot top up an inactive user account.", "USER_INACTIVE");

        var now = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var currency = options.Value.DefaultCurrency;

        await uow.ExecuteTransactionAsync(async () =>
        {
            var wallet = await wallets.GetByUserIdAsync(userId, ct);
            var isNew = wallet is null;
            wallet ??= new UserWallet
            {
                UserId = userId,
                BalanceMinor = 0,
                Currency = currency,
                UpdatedAtUtc = now
            };

            var before = wallet.BalanceMinor;
            var after = checked(before + request.AmountMinor);
            wallet.BalanceMinor = after;
            wallet.UpdatedAtUtc = now;

            if (isNew)
                await wallets.AddWalletAsync(wallet, ct);
            else
                await wallets.UpdateWalletAsync(wallet, ct);

            var entry = new WalletLedgerEntry
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                EntryType = WalletLedgerEntryType.TopUpCash,
                AmountDeltaMinor = request.AmountMinor,
                BalanceBeforeMinor = before,
                BalanceAfterMinor = after,
                PerformedByUserId = staffUserId,
                IdempotencyKey = idempotencyKey,
                Notes = string.IsNullOrWhiteSpace(request.Notes) ? "Cash top-up by staff" : request.Notes.Trim(),
                CreatedAtUtc = now
            };

            await wallets.AddLedgerEntryAsync(entry, ct);
        }, ct);

        return await GetWalletAsync(userId, ct: ct);
    }

    internal static WalletLedgerEntryResponse ToEntryResponse(WalletLedgerEntry entry) => new(
        entry.Id,
        entry.EntryType,
        entry.AmountDeltaMinor,
        entry.BalanceBeforeMinor,
        entry.BalanceAfterMinor,
        entry.PaymentTransactionId,
        entry.SessionId,
        entry.PerformedByUserId,
        entry.Notes,
        entry.CreatedAtUtc);
}
