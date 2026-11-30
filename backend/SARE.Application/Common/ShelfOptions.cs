namespace SARE.Application.Common;

public sealed class ShelfOptions
{
    public const string SectionName = "Shelf";

    // المدة التي يظل فيها سحب الرف مرشحًا للربط بسلة، وبعدها يظهر متأخرًا.
    public int CorrelationWindowSeconds { get; set; } = 180;
    public int OfflineThresholdSeconds { get; set; } = 360;
    public int DefaultTelemetryIntervalSeconds { get; set; } = 300;
    public int AlertTelemetryIntervalSeconds { get; set; } = 60;
    public short LowBatteryThresholdPct { get; set; } = 10;
    public short AlertBatteryThresholdPct { get; set; } = 15;
    public int OverdueAutoExpireSeconds { get; set; } = 86_400;
    public int MaintenanceIntervalSeconds { get; set; } = 600;
    public bool UseBackgroundCorrelation { get; set; } = true;
    public int TelemetryRateLimitPerMinute { get; set; } = 60;
}
