namespace SARE.Domain.Payments;

public class UserWallet
{
    public Guid UserId { get; set; }
    public long BalanceMinor { get; set; }
    public string Currency { get; set; } = "EGP";
    public DateTime UpdatedAtUtc { get; set; }
}
