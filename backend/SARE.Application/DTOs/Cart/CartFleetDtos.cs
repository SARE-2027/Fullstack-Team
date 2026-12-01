using SARE.Domain.Enums;

namespace SARE.Application.DTOs.Cart;

public sealed record CartFleetSnapshot(
    string CartId,
    CartStatus Status,
    short? BatteryPct,
    string? SwVersion,
    DateTime? LastSeenAt,
    Guid? ActiveSessionId
);

public sealed record CartFleetItemResponse(
    string CartId,
    string Status,
    short? BatteryPct,
    string? SwVersion,
    DateTime? LastSeenAt,
    bool IsOnline,
    bool IsLowBattery,
    bool HasActiveSession,
    Guid? ActiveSessionId
);

public sealed record CartDashboardSummaryResponse(
    int Total,
    int Active,
    int Disabled,
    int Online,
    int Offline,
    int InUse,
    int Idle,
    int LowBattery
);

public sealed record UpdateCartStatusRequest(CartStatus Status);

public sealed record CartTokenRotationResponse(
    string CartId,
    string HardwareToken,
    DateTime RotatedAtUtc
);
