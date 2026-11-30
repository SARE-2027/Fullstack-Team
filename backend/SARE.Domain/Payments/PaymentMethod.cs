namespace SARE.Domain.Payments;

public class PaymentMethod
{
    public string Code { get; set; } = string.Empty;
    public string ProviderKey { get; set; } = string.Empty;
    public string NameAr { get; set; } = string.Empty;
    public string NameEn { get; set; } = string.Empty;
    public string? DescriptionAr { get; set; }
    public string? DescriptionEn { get; set; }
    public string? IconKey { get; set; }
    public bool IsEnabled { get; set; } = true;
    public int SortOrder { get; set; }
    public bool RequiresAuthenticatedUser { get; set; }
    public bool SupportsKiosk { get; set; } = true;
    public bool SupportsMobile { get; set; } = true;
    public bool SupportsWalletTopUp { get; set; }
    public int? MinAmountMinor { get; set; }
    public int? MaxAmountMinor { get; set; }
    public int ExpiresInSeconds { get; set; } = 900;
    public string? SettingsJson { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
