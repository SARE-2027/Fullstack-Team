namespace SARE.Application.Common;

public sealed class RateLimitingOptions
{
    public const string SectionName = "RateLimiting";

    public int CartHardwareTelemetryPermitLimit { get; set; } = 60;
    public int AuthEndpointsPermitLimit { get; set; } = 20;
    public int PaymentWebhooksPermitLimit { get; set; } = 60;
    public int WindowSeconds { get; set; } = 60;
}
