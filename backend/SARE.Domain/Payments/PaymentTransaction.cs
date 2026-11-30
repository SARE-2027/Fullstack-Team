using SARE.Domain.Common;
using SARE.Domain.Enums;

namespace SARE.Domain.Payments;

public class PaymentTransaction : BaseEntity
{
    public PaymentPurpose Purpose { get; set; } = PaymentPurpose.SessionCheckout;
    public Guid? SessionId { get; set; }
    public Guid? UserId { get; set; }
    public string PaymentMethodCode { get; set; } = string.Empty;
    public string ProviderKey { get; set; } = string.Empty;
    public int AmountMinor { get; set; }
    public string Currency { get; set; } = "EGP";
    public PaymentStatus Status { get; set; } = PaymentStatus.Pending;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? ReferenceCode { get; set; }
    public string? ProviderTransactionId { get; set; }
    public PaymentActionType ActionType { get; set; } = PaymentActionType.None;
    public string? ActionPayload { get; set; }
    public string? MetadataJson { get; set; }
    public DateTime? CustomerSubmittedAtUtc { get; set; }
    public string? SenderIdentifier { get; set; }
    public string? SenderReference { get; set; }
    public string? ReceiptNumber { get; set; }
    public string? SessionVersionSnapshot { get; set; }
    public Guid? ConfirmedByUserId { get; set; }
    public PaymentVerificationSource VerificationSource { get; set; } = PaymentVerificationSource.None;
    public string? FailureCode { get; set; }
    public string? FailureReason { get; set; }
    public string? ReviewNotes { get; set; }
    public Guid? ReviewedByUserId { get; set; }
    public DateTime? ReviewedAtUtc { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
}
