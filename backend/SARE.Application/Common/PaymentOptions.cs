namespace SARE.Application.Common;

public sealed class PaymentOptions
{
    public const string SectionName = "Payments";

    public string DefaultCurrency { get; set; } = "EGP";
    public int DefaultExpirationSeconds { get; set; } = 900;
    public int CashierExpirationSeconds { get; set; } = 900;
    public bool EnableMockProvider { get; set; }
    public int ClaimCodeExpirationSeconds { get; set; } = 300;
    public string TransferInboxSecret { get; set; } = string.Empty;
    public string ClaimSigningSecret { get; set; } = string.Empty;
}
