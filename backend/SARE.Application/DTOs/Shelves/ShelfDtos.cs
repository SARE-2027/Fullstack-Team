using SARE.Domain.Enums;

namespace SARE.Application.DTOs.Shelves;

public record CreateShelfRequest(
    string? Label = null, Guid? VariantId = null, int? LowStockThreshold = null, string? SwVersion = null);

public record ShelfRegistrationResponse(
    string ShelfId, string HardwareToken, string Status, string? Label, Guid? VariantId,
    int LowStockThreshold, string? SwVersion);

public record ShelfTokenRotationResponse(
    string ShelfId, string HardwareToken, DateTime RotatedAtUtc);

public record AssignShelfVariantRequest(Guid? VariantId, int? LowStockThreshold = null, string? Label = null);

public record UpdateShelfStatusRequest(ShelfStatus Status);

public record UpdateShelfTelemetryRequest(
    int? CurrentWeightG = null, short? BatteryPct = null, string? SwVersion = null, ShelfStatus? Status = null);

public record ShelfTelemetryResponse(
    string ShelfId, string Status, int CurrentWeightG, int EstimatedQuantity, short? BatteryPct,
    int NextReportIntervalSeconds, DateTime AcknowledgedAt, bool HasWeightDrift = false);

public record ReportShelfMovementRequest(
    Guid EventId, int Sequence, int WeightBeforeG, int WeightAfterG, bool IsStable, DateTime OccurredAtUtc);

public record ShelfMovementMatchResponse(Guid SessionId, Guid CartMovementId, int Quantity, DateTime MatchedAtUtc);

public record ShelfMovementResponse(
    Guid Id, Guid EventId, int Sequence, string ShelfId, Guid VariantId, string MovementType,
    string ResolutionStatus, int WeightBeforeG, int WeightAfterG, int WeightDeltaG,
    int EstimatedQuantityDelta, int RemainingQuantity, bool IsMatched, Guid? MatchedSessionId,
    Guid? MatchedCartMovementId, Guid? CancelledByShelfMovementId, string? ReasonCode, bool IsOverdue,
    DateTime OccurredAtUtc, DateTime CreatedAt, DateTime? ResolvedAtUtc,
    IReadOnlyList<ShelfMovementMatchResponse>? Matches = null);

public record ShelfQuery(
    int Page = 1, int PageSize = 50, ShelfStatus? Status = null,
    bool? LowStockOnly = null, bool? OnlineOnly = null, string? Search = null);

public record ShelfSummaryResponse(
    string ShelfId, string? Label, string Status, Guid? VariantId, string? Barcode, string? ProductNameAr,
    string? ProductNameEn, int? UnitWeightG, int CurrentWeightG, int EstimatedQuantity, int LowStockThreshold,
    short? BatteryPct, string? SwVersion, DateTime? LastSeenAt, int LastMovementSequence, int NextSequence,
    int PendingPickupCount, int OverduePickupCount, int OpenAttentionCount, bool IsOnline, bool IsLowStock,
    bool HasWeightDrift = false);

public record ShelfMovementResult(
    Guid EventId, int NextSequence, ShelfMovementResponse Movement, ShelfSummaryResponse Shelf);

public record ShelfDashboardSummaryResponse(
    int TotalShelves, int ActiveShelves, int DisabledShelves, int RestockingShelves, int OnlineShelves,
    int OfflineShelves, int LowStockShelves, int LowBatteryShelves, int PendingPickupUnits,
    int OverduePickupUnits, int OpenAttentionMovements);
