using SARE.Domain.Enums;

namespace SARE.Application.DTOs.Payments;

public sealed record WalletLedgerEntryResponse(
    Guid Id,
    WalletLedgerEntryType EntryType,
    long AmountDeltaMinor,
    long BalanceBeforeMinor,
    long BalanceAfterMinor,
    Guid? PaymentTransactionId,
    Guid? SessionId,
    Guid? PerformedByUserId,
    string? Notes,
    DateTime CreatedAtUtc);

public sealed record WalletResponse(
    Guid UserId,
    long BalanceMinor,
    string Currency,
    DateTime UpdatedAtUtc,
    IReadOnlyList<WalletLedgerEntryResponse> RecentEntries);

public sealed record WalletTopUpRequest(
    string PaymentMethodCode,
    int AmountMinor,
    string? IdempotencyKey = null);

public sealed record AdminWalletTopUpRequest(
    int AmountMinor,
    string IdempotencyKey,
    string? Notes = null);
