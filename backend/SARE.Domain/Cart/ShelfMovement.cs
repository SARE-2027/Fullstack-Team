using SARE.Domain.Common;
using SARE.Domain.Enums;

namespace SARE.Domain.Cart;

public class ShelfMovement : BaseEntity
{
    public Guid EventId { get; set; }
    public int Sequence { get; set; }
    public string ShelfId { get; set; } = string.Empty;
    public Guid VariantId { get; set; }
    public int WeightBeforeG { get; set; }
    public int WeightAfterG { get; set; }
    public int WeightDeltaG { get; set; }
    public int EstimatedQuantityDelta { get; set; }
    // وحدات السحب التي لم تُحسم بعد (ربط بسلة أو إرجاع)؛ صفر لغير السحب.
    public int RemainingQuantity { get; set; }
    public ShelfMovementType MovementType { get; set; }
    public ShelfMovementStatus ResolutionStatus { get; set; }
    public string? ReasonCode { get; set; }
    public bool IsMatched { get; set; }
    public Guid? MatchedSessionId { get; set; }
    public Guid? MatchedCartMovementId { get; set; }
    public Guid? CancelledByShelfMovementId { get; set; }
    public string PayloadHash { get; set; } = string.Empty;
    public DateTime? ResolvedAtUtc { get; set; }
    public DateTime OccurredAtUtc { get; set; }
    public DateTime CreatedAt { get; set; }
    public List<ShelfMovementMatch> Matches { get; set; } = [];
}
