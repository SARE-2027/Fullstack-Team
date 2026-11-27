using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentValidation;
using Microsoft.Extensions.Options;
using SARE.Application.Common;
using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Security;
using SARE.Application.DTOs.Shelves;
using SARE.Domain.Cart;
using SARE.Domain.Catalog;
using SARE.Domain.Enums;

namespace SARE.Application.Services;

public sealed class ShelfService(
    IShelfRepository shelves,
    IProductVariantRepository variants,
    IShelfNotificationService notifications,
    ShelfWeightAnalyzer analyzer,
    IOptions<ShelfOptions> options,
    TimeProvider time,
    IValidator<CreateShelfRequest> createValidator,
    IValidator<AssignShelfVariantRequest> assignValidator,
    IValidator<UpdateShelfStatusRequest> statusValidator,
    IValidator<UpdateShelfTelemetryRequest> telemetryValidator,
    IValidator<ReportShelfMovementRequest> movementValidator) : IShelfService
{
    private const short LowBatteryPct = 10;
    private const short AlertBatteryPct = 15;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ShelfRegistrationResponse> RegisterShelfAsync(CreateShelfRequest request, CancellationToken ct = default)
    {
        request = request with { Label = Trim(request.Label), SwVersion = Trim(request.SwVersion) };
        await createValidator.ValidateAndThrowAsync(request, ct);
        if (request.VariantId.HasValue) await RequireVariantAsync(request.VariantId.Value, ct);

        var hardwareToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var shelf = new Shelf
        {
            Id = Guid.NewGuid().ToString("N"),
            TokenHash = TokenHasher.HashToken(hardwareToken),
            Label = request.Label,
            VariantId = request.VariantId,
            SwVersion = request.SwVersion,
            LowStockThreshold = request.LowStockThreshold ?? 2
        };
        await shelves.AddAsync(shelf, ct);
        return new ShelfRegistrationResponse(shelf.Id, hardwareToken, "active", shelf.Label, shelf.VariantId,
            shelf.LowStockThreshold, shelf.SwVersion);
    }

    public async Task<IReadOnlyList<ShelfSummaryResponse>> GetAllShelvesAsync(CancellationToken ct = default)
    {
        var now = Now();
        var rows = await shelves.GetAllSummaryProjectionsAsync(OverdueCutoff(now), ct);
        return rows.Select(row => ToSummary(row, now, options.Value)).ToList();
    }

    public Task<ShelfSummaryResponse> GetShelfSummaryAsync(string shelfId, CancellationToken ct = default) =>
        SummaryAsync(shelfId, ct);

    public async Task<ShelfSummaryResponse> AssignVariantAsync(string shelfId, AssignShelfVariantRequest request, CancellationToken ct = default)
    {
        request = request with { Label = Trim(request.Label) };
        await assignValidator.ValidateAndThrowAsync(request, ct);
        var shelf = await RequireShelfAsync(shelfId, ct);
        ProductVariant? variant = null;
        if (request.VariantId.HasValue) variant = await RequireVariantAsync(request.VariantId.Value, ct);

        shelf.VariantId = request.VariantId;
        if (request.Label is not null) shelf.Label = request.Label;
        if (request.LowStockThreshold.HasValue) shelf.LowStockThreshold = request.LowStockThreshold.Value;
        shelf.EstimatedQuantity = variant is null ? 0 : analyzer.QuantityFromWeight(shelf.CurrentWeightG, variant.WeightG);
        await shelves.SaveChangesAsync(ct);
        return await PublishShelfAsync(shelfId, [], ct);
    }

    public async Task<ShelfSummaryResponse> UpdateStatusAsync(string shelfId, UpdateShelfStatusRequest request, CancellationToken ct = default)
    {
        await statusValidator.ValidateAndThrowAsync(request, ct);
        var shelf = await RequireShelfAsync(shelfId, ct);
        var resolved = await ApplyStatusAsync(shelf, request.Status, Now(), ct);
        await shelves.SaveChangesAsync(ct);
        return await PublishShelfAsync(shelfId, resolved, ct);
    }

    public async Task<ShelfSummaryResponse> ReconcileShelfAsync(string shelfId, CancellationToken ct = default)
    {
        var shelf = await RequireShelfAsync(shelfId, ct);
        await RecountAsync(shelf, ct);
        var resolved = await ResolveAttentionAsync(shelf.Id, Now(), ct);
        await shelves.SaveChangesAsync(ct);
        return await PublishShelfAsync(shelfId, resolved, ct);
    }

    public async Task<IReadOnlyList<ShelfMovementResponse>> GetShelfMovementsAsync(
        string shelfId, bool pendingOnly = false, bool overdueOnly = false, int limit = 100, CancellationToken ct = default)
    {
        await RequireShelfAsync(shelfId, ct);
        var now = Now();
        var rows = await shelves.GetMovementsByShelfAsync(shelfId, pendingOnly,
            overdueOnly ? OverdueCutoff(now) : null, Math.Clamp(limit, 1, 500), ct);
        return rows.Select(row => ToMovementResponse(row, now, options.Value)).ToList();
    }

    public async Task<ShelfTelemetryResponse> UpdateTelemetryAsync(
        string shelfId, UpdateShelfTelemetryRequest request, string? hardwareToken = null, CancellationToken ct = default)
    {
        request = request with { SwVersion = Trim(request.SwVersion) };
        await telemetryValidator.ValidateAndThrowAsync(request, ct);
        var shelf = await shelves.GetByIdAsync(shelfId, ct);
        if (shelf is null || string.IsNullOrWhiteSpace(shelf.TokenHash) || string.IsNullOrWhiteSpace(hardwareToken)
            || !TokenHasher.VerifyToken(hardwareToken, shelf.TokenHash))
            throw new UnauthorizedException("رمز مصادقة الرف (X-Shelf-Token) غير صالح أو مفقود", "INVALID_SHELF_TOKEN");

        var now = Now();
        var resolved = new List<ShelfMovement>();
        if (request.BatteryPct is not null) shelf.BatteryPct = request.BatteryPct;
        if (request.SwVersion is not null) shelf.SwVersion = request.SwVersion;
        // وضع التزويد (Restocking) يغلقه الموظف فقط؛ التليمتري الدوري لا يخرج الرف منه.
        if (request.Status is not null && shelf.Status != ShelfStatus.Restocking)
            shelf.Status = request.Status.Value;
        if (request.CurrentWeightG.HasValue)
        {
            shelf.CurrentWeightG = request.CurrentWeightG.Value;
            if (shelf.VariantId.HasValue)
            {
                var (variant, tolerancePercent) = await RequireVariantWithToleranceAsync(shelf.VariantId.Value, ct);
                if (shelf.LastMovementSequence == 0 && shelf.EstimatedQuantity == 0 && shelf.CurrentWeightG > 0)
                    shelf.EstimatedQuantity = analyzer.QuantityFromWeight(shelf.CurrentWeightG, variant.WeightG);
                else if (shelf.Status == ShelfStatus.Active
                    && analyzer.MatchesExpectedTotalWeight(shelf.CurrentWeightG, shelf.EstimatedQuantity, variant.WeightG, tolerancePercent))
                    resolved.AddRange(await ResolveAttentionAsync(shelf.Id, now, ct));
            }
        }
        shelf.LastSeenAt = now;
        await shelves.SaveChangesAsync(ct);

        await PublishShelfAsync(shelfId, resolved, ct);
        if (shelf.BatteryPct is <= LowBatteryPct)
            await notifications.NotifyLowShelfBatteryAsync(shelf.Id, shelf.BatteryPct.Value, ct);
        if (IsLowStock(shelf))
            await notifications.NotifyLowShelfStockAsync(shelf.Id, shelf.Label, shelf.VariantId!.Value,
                shelf.EstimatedQuantity, shelf.LowStockThreshold, ct);

        var interval = shelf.Status == ShelfStatus.Disabled || shelf.BatteryPct is <= AlertBatteryPct
            ? options.Value.AlertTelemetryIntervalSeconds : options.Value.DefaultTelemetryIntervalSeconds;
        return new ShelfTelemetryResponse(shelf.Id, StatusName(shelf.Status), shelf.CurrentWeightG,
            shelf.EstimatedQuantity, shelf.BatteryPct, interval, now);
    }

    public async Task<ShelfMovementResult> ReportMovementAsync(string shelfId, ReportShelfMovementRequest request, CancellationToken ct = default)
    {
        await movementValidator.ValidateAndThrowAsync(request, ct);
        request = request with { OccurredAtUtc = Microseconds(request.OccurredAtUtc) };
        var payloadHash = Hash(request);

        var existing = await shelves.GetMovementByEventIdAsync(request.EventId, ct);
        if (existing is not null) return await ReplayAsync(existing, shelfId, payloadHash, ct);

        var shelf = await RequireShelfAsync(shelfId, ct);
        if (shelf.Status == ShelfStatus.Disabled)
            throw new BusinessRuleException("Shelf is disabled.", "SHELF_DISABLED");
        if (!shelf.VariantId.HasValue)
            throw new BusinessRuleException("Shelf has no assigned product variant.", "SHELF_VARIANT_NOT_ASSIGNED");
        if (request.Sequence != shelf.LastMovementSequence + 1)
            throw new ConflictException($"Expected sequence {shelf.LastMovementSequence + 1}.", "SEQUENCE_GAP");

        var (variant, tolerancePercent) = await RequireVariantWithToleranceAsync(shelf.VariantId.Value, ct);
        var attention = await shelves.GetOpenAttentionMovementsForShelfAsync(shelf.Id, ct);
        var analysis = analyzer.Analyze(request.WeightBeforeG, request.WeightAfterG, variant.WeightG,
            tolerancePercent, shelf.Status, shelf.EstimatedQuantity, attention.Count > 0);

        var now = Now();
        var movement = new ShelfMovement
        {
            Id = Guid.NewGuid(),
            EventId = request.EventId,
            Sequence = request.Sequence,
            ShelfId = shelf.Id,
            VariantId = variant.Id,
            WeightBeforeG = request.WeightBeforeG,
            WeightAfterG = request.WeightAfterG,
            WeightDeltaG = request.WeightAfterG - request.WeightBeforeG,
            EstimatedQuantityDelta = analysis.EstimatedQuantityDelta,
            RemainingQuantity = analysis.RemainingQuantity,
            MovementType = analysis.MovementType,
            ResolutionStatus = analysis.Status,
            ReasonCode = analysis.ReasonCode,
            PayloadHash = payloadHash,
            OccurredAtUtc = request.OccurredAtUtc,
            CreatedAt = now,
            ResolvedAtUtc = analysis.Status == ShelfMovementStatus.Resolved ? now : null
        };

        shelf.CurrentWeightG = request.WeightAfterG;
        shelf.EstimatedQuantity = analysis.NewEstimatedQuantity;
        shelf.LastMovementSequence = request.Sequence;
        shelf.LastSeenAt = now;

        var touched = new List<ShelfMovement>();
        if (analysis.MovementType == ShelfMovementType.Return)
        {
            // الإرجاع يغلق سحبات Pending فقط (الأقدم أولًا)، ولا يمس ما رُبط بسلة.
            var toReturn = analysis.EstimatedQuantityDelta;
            foreach (var pickup in await shelves.GetOpenPendingPickupsForShelfAsync(shelf.Id, ct))
            {
                if (toReturn <= 0) break;
                var take = Math.Min(pickup.RemainingQuantity, toReturn);
                pickup.RemainingQuantity -= take;
                toReturn -= take;
                if (pickup.RemainingQuantity == 0)
                {
                    pickup.ResolutionStatus = ShelfMovementStatus.ReturnedToShelf;
                    pickup.CancelledByShelfMovementId = movement.Id;
                    pickup.ResolvedAtUtc = now;
                }
                touched.Add(pickup);
            }
        }
        if (analysis.ClearsOpenAttention)
        {
            foreach (var item in attention) Resolve(item, now);
            touched.AddRange(attention);
        }

        if (!await shelves.TrySaveMovementAsync(shelf, movement, ct))
        {
            var winner = await shelves.GetMovementByEventIdAsync(request.EventId, ct)
                ?? throw new ConflictException("Retry the same eventId.");
            return await ReplayAsync(winner, shelfId, payloadHash, ct);
        }

        var summary = await SummaryAsync(shelfId, ct);
        var response = ToMovementResponse(movement, now, options.Value);
        await notifications.NotifyShelfUpdatedAsync(summary, ct);
        await notifications.NotifyShelfMovementUpdatedAsync(response, ct);
        foreach (var item in touched)
            await notifications.NotifyShelfMovementUpdatedAsync(ToMovementResponse(item, now, options.Value), ct);
        if (analysis.Status == ShelfMovementStatus.RequiresAttention)
            await notifications.NotifyShelfAnomalyAsync(shelf.Id, shelf.Label, movement.MovementType.ToString(),
                movement.WeightDeltaG, movement.ReasonCode, ct);
        if (analysis.MovementType == ShelfMovementType.Pickup && IsLowStock(shelf))
            await notifications.NotifyLowShelfStockAsync(shelf.Id, shelf.Label, variant.Id,
                shelf.EstimatedQuantity, shelf.LowStockThreshold, ct);
        return new ShelfMovementResult(movement.EventId, summary.NextSequence, response, summary);
    }

    public async Task<ShelfDashboardSummaryResponse> GetDashboardSummaryAsync(CancellationToken ct = default)
    {
        var now = Now();
        var data = await shelves.GetDashboardProjectionAsync(
            now.AddSeconds(-options.Value.OfflineThresholdSeconds), OverdueCutoff(now), ct);
        return new ShelfDashboardSummaryResponse(data.Total, data.Active, data.Disabled, data.Restocking,
            data.Online, data.Total - data.Online, data.LowStock, data.LowBattery,
            data.PendingPickupUnits, data.OverduePickupUnits, data.OpenAttentionMovements);
    }

    public static ShelfMovementResponse ToMovementResponse(ShelfMovement movement, DateTime now, ShelfOptions options) => new(
        movement.Id, movement.EventId, movement.Sequence, movement.ShelfId, movement.VariantId,
        movement.MovementType.ToString(), movement.ResolutionStatus.ToString(), movement.WeightBeforeG,
        movement.WeightAfterG, movement.WeightDeltaG, movement.EstimatedQuantityDelta, movement.RemainingQuantity,
        movement.IsMatched, movement.MatchedSessionId, movement.MatchedCartMovementId,
        movement.CancelledByShelfMovementId, movement.ReasonCode,
        movement.MovementType == ShelfMovementType.Pickup && movement.ResolutionStatus == ShelfMovementStatus.Pending
            && movement.CreatedAt < now.AddSeconds(-options.CorrelationWindowSeconds),
        movement.OccurredAtUtc, movement.CreatedAt, movement.ResolvedAtUtc);

    public static ShelfSummaryResponse ToSummary(ShelfSummaryProjection row, DateTime now, ShelfOptions options)
    {
        var shelf = row.Shelf;
        return new ShelfSummaryResponse(shelf.Id, shelf.Label, StatusName(shelf.Status), shelf.VariantId, row.Barcode,
            row.ProductNameAr, row.ProductNameEn, row.UnitWeightG, shelf.CurrentWeightG, shelf.EstimatedQuantity,
            shelf.LowStockThreshold, shelf.BatteryPct, shelf.SwVersion, shelf.LastSeenAt, shelf.LastMovementSequence,
            shelf.LastMovementSequence + 1, row.PendingPickupCount, row.OverduePickupCount, row.OpenAttentionCount,
            shelf.LastSeenAt.HasValue && shelf.LastSeenAt.Value >= now.AddSeconds(-options.OfflineThresholdSeconds),
            IsLowStock(shelf));
    }

    private static bool IsLowStock(Shelf shelf) =>
        shelf.VariantId.HasValue && shelf.Status == ShelfStatus.Active && shelf.EstimatedQuantity <= shelf.LowStockThreshold;

    private static string StatusName(ShelfStatus status) => status switch
    {
        ShelfStatus.Active => "active",
        ShelfStatus.Disabled => "disabled",
        _ => "restocking"
    };

    private DateTime Now() => time.GetUtcNow().UtcDateTime;

    private DateTime OverdueCutoff(DateTime now) => now.AddSeconds(-options.Value.CorrelationWindowSeconds);

    private async Task<Shelf> RequireShelfAsync(string shelfId, CancellationToken ct) =>
        await shelves.GetByIdAsync(shelfId, ct) ?? throw new NotFoundException("Shelf", shelfId);

    private async Task<ProductVariant> RequireVariantAsync(Guid variantId, CancellationToken ct) =>
        await variants.FindAsync(variantId, ct) ?? throw new NotFoundException("Variant", variantId);

    private async Task<(ProductVariant Variant, decimal? TolerancePercent)> RequireVariantWithToleranceAsync(Guid variantId, CancellationToken ct)
    {
        var variant = await RequireVariantAsync(variantId, ct);
        var product = await variants.GetProductAsync(variant.ProductId, ct);
        return (variant, product?.WeightTolerancePercent);
    }

    private async Task<ShelfSummaryResponse> SummaryAsync(string shelfId, CancellationToken ct)
    {
        var now = Now();
        var row = await shelves.GetSummaryProjectionAsync(shelfId, OverdueCutoff(now), ct)
            ?? throw new NotFoundException("Shelf", shelfId);
        return ToSummary(row, now, options.Value);
    }

    private async Task<ShelfSummaryResponse> PublishShelfAsync(string shelfId, IReadOnlyList<ShelfMovement> resolved, CancellationToken ct)
    {
        var summary = await SummaryAsync(shelfId, ct);
        await notifications.NotifyShelfUpdatedAsync(summary, ct);
        var now = Now();
        foreach (var movement in resolved)
            await notifications.NotifyShelfMovementUpdatedAsync(ToMovementResponse(movement, now, options.Value), ct);
        return summary;
    }

    // مغادرة وضع التزويد تعيد حساب المخزون من الوزن الحالي وتغلق تنبيهات المراجعة.
    private async Task<IReadOnlyList<ShelfMovement>> ApplyStatusAsync(
        Shelf shelf, ShelfStatus status, DateTime now, CancellationToken ct)
    {
        var leavingRestock = shelf.Status == ShelfStatus.Restocking && status != ShelfStatus.Restocking;
        shelf.Status = status;
        if (!leavingRestock) return [];
        await RecountAsync(shelf, ct);
        return await ResolveAttentionAsync(shelf.Id, now, ct);
    }

    private async Task RecountAsync(Shelf shelf, CancellationToken ct)
    {
        if (!shelf.VariantId.HasValue) return;
        var variant = await RequireVariantAsync(shelf.VariantId.Value, ct);
        shelf.EstimatedQuantity = analyzer.QuantityFromWeight(shelf.CurrentWeightG, variant.WeightG);
    }

    private async Task<IReadOnlyList<ShelfMovement>> ResolveAttentionAsync(string shelfId, DateTime now, CancellationToken ct)
    {
        var open = await shelves.GetOpenAttentionMovementsForShelfAsync(shelfId, ct);
        foreach (var movement in open) Resolve(movement, now);
        return open;
    }

    private static void Resolve(ShelfMovement movement, DateTime now)
    {
        movement.ResolutionStatus = ShelfMovementStatus.Resolved;
        movement.ResolvedAtUtc = now;
    }

    private async Task<ShelfMovementResult> ReplayAsync(ShelfMovement saved, string shelfId, string payloadHash, CancellationToken ct)
    {
        if (saved.ShelfId != shelfId || saved.PayloadHash != payloadHash)
            throw new ConflictException("eventId was used for another message.", "EVENT_ID_REUSED");
        var summary = await SummaryAsync(shelfId, ct);
        return new ShelfMovementResult(saved.EventId, summary.NextSequence,
            ToMovementResponse(saved, Now(), options.Value), summary);
    }

    private static string? Trim(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    // PostgreSQL يحفظ microseconds؛ توحيد الدقة يمنع اختلاف البصمة بسبب كسور ticks الزائدة.
    private static DateTime Microseconds(DateTime value) => value.AddTicks(-(value.Ticks % 10));

    private static string Hash(ReportShelfMovementRequest request) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request, JsonOptions))));
}
