using SARE.Domain.Enums;

namespace SARE.Domain.Cart;

public class Shelf
{
    public string Id { get; set; } = string.Empty;
    public string TokenHash { get; set; } = string.Empty;
    public string? Label { get; set; }
    public Guid? VariantId { get; set; }
    public ShelfStatus Status { get; set; } = ShelfStatus.Active;
    public int CurrentWeightG { get; set; }
    public int EstimatedQuantity { get; set; }
    public int LowStockThreshold { get; set; } = 2;
    public short? BatteryPct { get; set; }
    public bool LowBatteryAlertActive { get; set; }
    public bool LowStockAlertActive { get; set; }
    public string? SwVersion { get; set; }
    public DateTime? LastSeenAt { get; set; }
    public int LastMovementSequence { get; set; }
}
