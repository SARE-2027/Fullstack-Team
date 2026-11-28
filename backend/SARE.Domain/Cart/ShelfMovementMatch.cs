using SARE.Domain.Common;

namespace SARE.Domain.Cart;

public class ShelfMovementMatch : BaseEntity
{
    public Guid ShelfMovementId { get; set; }
    public Guid SessionId { get; set; }
    public Guid CartMovementId { get; set; }
    public int Quantity { get; set; }
    public DateTime MatchedAtUtc { get; set; }
}
