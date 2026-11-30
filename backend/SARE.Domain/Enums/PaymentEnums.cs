namespace SARE.Domain.Enums;

public enum PaymentPurpose
{
    SessionCheckout,
    WalletTopUp
}

public enum PaymentStatus
{
    Pending,
    Succeeded,
    Failed,
    Cancelled,
    Expired,
    NeedsReview,
    Refunded
}

public enum PaymentActionType
{
    None,
    QrUrl,
    CashierCode,
    TransferInstructions
}

public enum PaymentVerificationSource
{
    None,
    Instant,
    CashierManual,
    TransferAutoMatch,
    Webhook,
    MockSimulation
}

public enum WalletLedgerEntryType
{
    TopUpCash,
    TopUpTransfer,
    SessionPayment,
    Refund,
    Adjustment
}
