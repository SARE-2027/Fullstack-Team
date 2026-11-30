using SARE.Domain.Common;

namespace SARE.Domain.Payments;

public class PaymentWebhookEvent : BaseEntity
{
    public string ProviderKey { get; set; } = string.Empty;
    public string ExternalEventId { get; set; } = string.Empty;
    public Guid? PaymentTransactionId { get; set; }
    public string EventType { get; set; } = string.Empty;
    public bool SignatureValid { get; set; }
    public string ProcessingOutcome { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = string.Empty;
    public DateTime ReceivedAtUtc { get; set; }
    public DateTime? ProcessedAtUtc { get; set; }
}
