namespace SARE.Application.Common;

public sealed class ShelfOptions
{
    public const string SectionName = "Shelf";

    // المدة التي يظل فيها سحب الرف مرشحًا للربط بسلة، وبعدها يظهر متأخرًا.
    public int CorrelationWindowSeconds { get; set; } = 180;
    public int OfflineThresholdSeconds { get; set; } = 360;
    public int DefaultTelemetryIntervalSeconds { get; set; } = 300;
    public int AlertTelemetryIntervalSeconds { get; set; } = 60;
}
