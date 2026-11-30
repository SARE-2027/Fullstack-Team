using SARE.Domain.Common;
using SARE.Domain.Enums;

namespace SARE.Domain.Payments;

public class WalletLedgerEntry : BaseEntity
{
    public Guid UserId { get; set; }
    public WalletLedgerEntryType EntryType { get; set; }
    public long AmountDeltaMinor { get; set; }
    public long BalanceBeforeMinor { get; set; }
    public long BalanceAfterMinor { get; set; }
    public Guid? PaymentTransactionId { get; set; }
    public Guid? SessionId { get; set; }
    public Guid? PerformedByUserId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Notes { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
