using SARE.Application.DTOs.Cart;

namespace SARE.Application.Common;

public static class CartFleetRules
{
    public const int OfflineThresholdSeconds = 360;
    public const short LowBatteryThresholdPct = 10;
    public const short AlertBatteryThresholdPct = 15;
    public const int AlertTelemetryIntervalSeconds = 60;
    public const int ActiveSessionTelemetryIntervalSeconds = 120;
    public const int IdleTelemetryIntervalSeconds = 300;
    public const int PresenceCheckIntervalSeconds = 60;

    public static DateTime OnlineCutoff(DateTime utcNow) =>
        utcNow.AddSeconds(-OfflineThresholdSeconds);

    public static CartFleetItemResponse ToResponse(CartFleetSnapshot snapshot, DateTime utcNow)
    {
        var cutoff = OnlineCutoff(utcNow);
        return new CartFleetItemResponse(
            CartId: snapshot.CartId,
            Status: snapshot.Status.ToString().ToLowerInvariant(),
            BatteryPct: snapshot.BatteryPct,
            SwVersion: snapshot.SwVersion,
            LastSeenAt: snapshot.LastSeenAt,
            IsOnline: snapshot.LastSeenAt.HasValue && snapshot.LastSeenAt.Value >= cutoff,
            IsLowBattery: snapshot.BatteryPct.HasValue && snapshot.BatteryPct.Value <= LowBatteryThresholdPct,
            HasActiveSession: snapshot.ActiveSessionId.HasValue,
            ActiveSessionId: snapshot.ActiveSessionId);
    }
}
