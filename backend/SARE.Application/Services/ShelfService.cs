using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentValidation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SARE.Application.Common;
using SARE.Application.Common.DTOs;
using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces;
using SARE.Application.Common.Security;
using SARE.Application.DTOs.Shelves;
using SARE.Domain.Cart;
using SARE.Domain.Enums;

namespace SARE.Application.Services;

public sealed class ShelfService(
    IShelfRepository shelves,
    IShelfNotificationService notifications,
    ShelfWeightAnalyzer analyzer,
    IOptions<ShelfOptions> options,
    TimeProvider time,
    ILogger<ShelfService> logger,
    IValidator<CreateShelfRequest> createValidator,
    IValidator<AssignShelfVariantRequest> assignValidator,
    IValidator<UpdateShelfStatusRequest> statusValidator,
    IValidator<UpdateShelfTelemetryRequest> telemetryValidator,
    IValidator<ReportShelfMovementRequest> movementValidator,
    IValidator<ShelfQuery>? queryValidator = null,
    IHardwarePresenceTracker? presenceTracker = null) : IShelfService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ShelfRegistrationResponse> RegisterShelfAsync(CreateShelfRequest request, CancellationToken ct = default)
    {
        request = request with { Label = Trim(request.Label), SwVersion = Trim(request.SwVersion) };
        await createValidator.ValidateAndThrowAsync(request, ct);
        if (request.VariantId.HasValue) await RequireVariantWeightAsync(request.VariantId.Value, ct);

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
        await PublishShelfAsync(shelf.Id, [], ct);
        return new ShelfRegistrationResponse(shelf.Id, hardwareToken, "active", shelf.Label, shelf.VariantId,
            shelf.LowStockThreshold, shelf.SwVersion);
    }

    public async Task<ShelfTokenRotationResponse> RotateShelfTokenAsync(string shelfId, CancellationToken ct = default)
    {
        var shelf = await RequireShelfAsync(shelfId, ct);
        var hardwareToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        shelf.TokenHash = TokenHasher.HashToken(hardwareToken);
        await shelves.SaveChangesAsync(ct);
        await notifications.RevokeShelfConnectionsAsync(shelf.Id, ct);
        return new ShelfTokenRotationResponse(shelf.Id, hardwareToken, Now());
    }

    public async Task<PagedResponse<ShelfSummaryResponse>> GetShelvesAsync(ShelfQuery query, CancellationToken ct = default)
    {
        if (queryValidator is not null)
            await queryValidator.ValidateAndThrowAsync(query, ct);

        var now = Now();
        var opts = options.Value;
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 200);
        var (rows, totalCount) = await shelves.GetPagedSummaryProjectionsAsync(
            query, now.AddSeconds(-opts.OfflineThresholdSeconds), OverdueCutoff(now), ct);
        var items = rows.Select(row => ToSummary(row, now, opts, analyzer)).ToList();
        return new PagedResponse<ShelfSummaryResponse>(items, totalCount, page, pageSize);
    }

    public Task<ShelfSummaryResponse> GetShelfSummaryAsync(string shelfId, CancellationToken ct = default) =>
        SummaryAsync(shelfId, ct);

    public async Task<ShelfSummaryResponse> AssignVariantAsync(string shelfId, AssignShelfVariantRequest request, CancellationToken ct = default)
    {
        request = request with { Label = Trim(request.Label) };
        await assignValidator.ValidateAndThrowAsync(request, ct);
        var shelf = await RequireShelfAsync(shelfId, ct);
        ShelfVariantWeightInfo? variant = null;
        if (request.VariantId.HasValue) variant = await RequireVariantWeightAsync(request.VariantId.Value, ct);

        var now = Now();
        var resolved = new List<ShelfMovement>();
        if (shelf.VariantId != request.VariantId)
        {
            var openPending = await shelves.GetOpenPendingPickupsForShelfAsync(shelf.Id, variantId: null, ct: ct);
            foreach (var pickup in openPending)
            {
                pickup.RemainingQuantity = 0;
                pickup.ResolutionStatus = ShelfMovementStatus.Resolved;
                pickup.ReasonCode = "VARIANT_REASSIGNED";
                pickup.ResolvedAtUtc = now;
                resolved.Add(pickup);
            }
            var openAttention = await shelves.GetOpenAttentionMovementsForShelfAsync(shelf.Id, ct: ct);
            foreach (var item in openAttention)
            {
                item.ResolutionStatus = ShelfMovementStatus.Resolved;
                item.ReasonCode = "VARIANT_REASSIGNED";
                item.ResolvedAtUtc = now;
                resolved.Add(item);
            }
            shelf.LowStockAlertActive = false;
        }

        shelf.VariantId = request.VariantId;
        if (request.Label is not null) shelf.Label = request.Label;
        if (request.LowStockThreshold.HasValue) shelf.LowStockThreshold = request.LowStockThreshold.Value;
        shelf.EstimatedQuantity = variant is null ? 0 : analyzer.QuantityFromWeight(shelf.CurrentWeightG, variant.WeightG);
        if (!IsLowStock(shelf)) shelf.LowStockAlertActive = false;
        await shelves.SaveChangesAsync(ct);
        return await PublishShelfAsync(shelfId, resolved, ct);
    }

    public async Task<ShelfSummaryResponse> UpdateStatusAsync(string shelfId, UpdateShelfStatusRequest request, CancellationToken ct = default)
    {
        await statusValidator.ValidateAndThrowAsync(request, ct);
        var shelf = await RequireShelfAsync(shelfId, ct);
        var resolved = await ApplyStatusAsync(shelf, request.Status, Now(), ct);
        if (!IsLowStock(shelf)) shelf.LowStockAlertActive = false;
        await shelves.SaveChangesAsync(ct);
        return await PublishShelfAsync(shelfId, resolved, ct);
    }

    public async Task<ShelfSummaryResponse> ReconcileShelfAsync(
        string shelfId, bool includeOverduePickups = false, CancellationToken ct = default)
    {
        var shelf = await RequireShelfAsync(shelfId, ct);
        var now = Now();
        await RecountAsync(shelf, ct);
        var resolved = new List<ShelfMovement>();
        resolved.AddRange(await ResolveAttentionAsync(shelf.Id, now, ct));
        if (includeOverduePickups)
        {
            var overdue = await shelves.GetOverduePendingPickupsForShelfAsync(shelf.Id, OverdueCutoff(now), ct: ct);
            foreach (var pickup in overdue)
            {
                pickup.RemainingQuantity = 0;
                pickup.ResolutionStatus = ShelfMovementStatus.Resolved;
                pickup.ReasonCode = "OVERDUE_RECONCILED";
                pickup.ResolvedAtUtc = now;
                resolved.Add(pickup);
            }
        }
        if (!IsLowStock(shelf)) shelf.LowStockAlertActive = false;
        await shelves.SaveChangesAsync(ct);
        return await PublishShelfAsync(shelfId, resolved, ct);
    }

    public async Task<ShelfSummaryResponse> ResolveMovementAsync(string shelfId, Guid movementId, CancellationToken ct = default)
    {
        await RequireShelfAsync(shelfId, ct);
        var movement = await shelves.GetMovementByIdForShelfAsync(shelfId, movementId, ct)
            ?? throw new NotFoundException("ShelfMovement", movementId);
        if (movement.ResolutionStatus is not (ShelfMovementStatus.Pending or ShelfMovementStatus.RequiresAttention))
            return await SummaryAsync(shelfId, ct);

        movement.RemainingQuantity = 0;
        movement.ResolutionStatus = ShelfMovementStatus.Resolved;
        movement.ReasonCode ??= "MANUALLY_RESOLVED";
        movement.ResolvedAtUtc = Now();
        await shelves.SaveChangesAsync(ct);
        return await PublishShelfAsync(shelfId, [movement], ct);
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
            throw new UnauthorizedException("Shelf authentication token (X-Shelf-Token) is missing or invalid.", "INVALID_SHELF_TOKEN");

        return await ApplyTelemetryAsync(shelf, request, ct);
    }

    public async Task<ShelfTelemetryResponse> UpdateAuthenticatedTelemetryAsync(
        string shelfId, UpdateShelfTelemetryRequest request, CancellationToken ct = default)
    {
        request = request with { SwVersion = Trim(request.SwVersion) };
        await telemetryValidator.ValidateAndThrowAsync(request, ct);
        var shelf = await RequireShelfAsync(shelfId, ct);
        return await ApplyTelemetryAsync(shelf, request, ct);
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

        var variant = await RequireVariantWeightAsync(shelf.VariantId.Value, ct);
        var hasOpenAttention = await shelves.HasOpenAttentionAsync(shelf.Id, ct);
        if (shelf.LastMovementSequence > 0)
        {
            var baselineTolerance = Math.Max(1, analyzer.EffectiveTolerance(1, variant.WeightG, variant.TolerancePercent));
            if (Math.Abs(request.WeightBeforeG - shelf.CurrentWeightG) > baselineTolerance)
            {
                logger.LogWarning(
                    "Shelf {ShelfId} weight baseline drift on sequence {Sequence}: expected {ExpectedWeightG}g, reported {ReportedWeightG}g.",
                    shelf.Id, request.Sequence, shelf.CurrentWeightG, request.WeightBeforeG);
            }
        }

        var analysis = analyzer.Analyze(request.WeightBeforeG, request.WeightAfterG, variant.WeightG,
            variant.TolerancePercent, shelf.Status, shelf.EstimatedQuantity, hasOpenAttention);

        var now = Now();
        var movement = new ShelfMovement
        {
            Id = Guid.NewGuid(),
            EventId = request.EventId,
            Sequence = request.Sequence,
            ShelfId = shelf.Id,
            VariantId = variant.VariantId,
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

        var isLowStock = IsLowStock(shelf);
        var shouldAlertStock = analysis.MovementType == ShelfMovementType.Pickup && isLowStock && !shelf.LowStockAlertActive;
        shelf.LowStockAlertActive = isLowStock;

        var touched = new List<ShelfMovement>();
        if (analysis.MovementType == ShelfMovementType.Return)
        {
            // الإرجاع يغلق سحبات Pending فقط لنفس المنتج (الأقدم أولًا)، ولا يمس ما رُبط بسلة.
            var toReturn = analysis.EstimatedQuantityDelta;
            foreach (var pickup in await shelves.GetOpenPendingPickupsForShelfAsync(shelf.Id, variant.VariantId, ct: ct))
            {
                if (toReturn <= 0) break;
                var take = Math.Min(pickup.RemainingQuantity, toReturn);
                pickup.RemainingQuantity -= take;
                toReturn -= take;
                if (pickup.RemainingQuantity == 0)
                {
                    if (pickup.IsMatched)
                    {
                        pickup.ResolutionStatus = ShelfMovementStatus.Resolved;
                        pickup.ReasonCode = "PARTIALLY_MATCHED_AND_RETURNED";
                    }
                    else
                    {
                        pickup.ResolutionStatus = ShelfMovementStatus.ReturnedToShelf;
                    }
                    pickup.CancelledByShelfMovementId = movement.Id;
                    pickup.ResolvedAtUtc = now;
                }
                touched.Add(pickup);
            }
        }
        if (analysis.ClearsOpenAttention)
        {
            var openAttention = await shelves.GetOpenAttentionMovementsForShelfAsync(shelf.Id, ct: ct);
            foreach (var item in openAttention) Resolve(item, now);
            touched.AddRange(openAttention);
        }

        if (!await shelves.TrySaveMovementAsync(shelf, movement, ct))
        {
            var winner = await shelves.GetMovementByEventIdAsync(request.EventId, ct)
                ?? throw new ConflictException("Retry the same eventId.");
            return await ReplayAsync(winner, shelfId, payloadHash, ct);
        }

        presenceTracker?.MarkOnline(HardwareDeviceKind.Shelf, shelf.Id);

        var summary = await SummaryAsync(shelfId, ct);
        var opts = options.Value;
        var response = ToMovementResponse(movement, now, opts);
        var notifyTasks = new List<Task>(2 + touched.Count + 2)
        {
            notifications.NotifyShelfUpdatedAsync(summary, ct),
            notifications.NotifyShelfMovementUpdatedAsync(response, ct)
        };
        foreach (var item in touched)
            notifyTasks.Add(notifications.NotifyShelfMovementUpdatedAsync(ToMovementResponse(item, now, opts), ct));
        if (analysis.Status == ShelfMovementStatus.RequiresAttention)
            notifyTasks.Add(notifications.NotifyShelfAnomalyAsync(shelf.Id, shelf.Label, movement.MovementType.ToString(),
                movement.WeightDeltaG, movement.ReasonCode, ct));
        if (shouldAlertStock)
            notifyTasks.Add(notifications.NotifyLowShelfStockAsync(shelf.Id, shelf.Label, variant.VariantId,
                shelf.EstimatedQuantity, shelf.LowStockThreshold, ct));
        await Task.WhenAll(notifyTasks);
        return new ShelfMovementResult(movement.EventId, summary.NextSequence, response, summary);
    }

    public async Task<ShelfDashboardSummaryResponse> GetDashboardSummaryAsync(CancellationToken ct = default)
    {
        var now = Now();
        var opts = options.Value;
        var data = await shelves.GetDashboardProjectionAsync(
            now.AddSeconds(-opts.OfflineThresholdSeconds), OverdueCutoff(now), opts.LowBatteryThresholdPct, ct);
        return new ShelfDashboardSummaryResponse(data.Total, data.Active, data.Disabled, data.Restocking,
            data.Online, data.Total - data.Online, data.LowStock, data.LowBattery,
            data.PendingPickupUnits, data.OverduePickupUnits, data.OpenAttentionMovements);
    }

    public async Task<int> ExpireOverduePickupsAsync(CancellationToken ct = default)
    {
        var expireSeconds = options.Value.OverdueAutoExpireSeconds;
        if (expireSeconds <= 0) return 0;
        var now = Microseconds(Now());
        var expired = await shelves.ExpireOverduePickupsAsync(now.AddSeconds(-expireSeconds), now, ct);
        if (expired.Count == 0) return 0;

        var opts = options.Value;
        var affectedShelfIds = expired.Select(movement => movement.ShelfId).Distinct().ToArray();
        var summaries = await shelves.GetSummaryProjectionsByIdsAsync(affectedShelfIds, OverdueCutoff(now), ct);

        var notifyTasks = new List<Task>(summaries.Count + expired.Count);
        foreach (var row in summaries)
            notifyTasks.Add(notifications.NotifyShelfUpdatedAsync(ToSummary(row, now, opts, analyzer), ct));
        foreach (var movement in expired)
            notifyTasks.Add(notifications.NotifyShelfMovementUpdatedAsync(ToMovementResponse(movement, now, opts), ct));
        await Task.WhenAll(notifyTasks);
        return expired.Count;
    }

    public static ShelfMovementResponse ToMovementResponse(ShelfMovement movement, DateTime now, ShelfOptions options) => new(
        movement.Id, movement.EventId, movement.Sequence, movement.ShelfId, movement.VariantId,
        movement.MovementType.ToString(), movement.ResolutionStatus.ToString(), movement.WeightBeforeG,
        movement.WeightAfterG, movement.WeightDeltaG, movement.EstimatedQuantityDelta, movement.RemainingQuantity,
        movement.IsMatched, movement.MatchedSessionId, movement.MatchedCartMovementId,
        movement.CancelledByShelfMovementId, movement.ReasonCode,
        movement.MovementType == ShelfMovementType.Pickup && movement.ResolutionStatus == ShelfMovementStatus.Pending
            && movement.CreatedAt < now.AddSeconds(-options.CorrelationWindowSeconds),
        movement.OccurredAtUtc, movement.CreatedAt, movement.ResolvedAtUtc,
        movement.Matches.Count == 0
            ? null
            : movement.Matches
                .OrderBy(match => match.MatchedAtUtc)
                .Select(match => new ShelfMovementMatchResponse(
                    match.SessionId, match.CartMovementId, match.Quantity, match.MatchedAtUtc))
                .ToList());

    public static ShelfSummaryResponse ToSummary(
        ShelfSummaryProjection row, DateTime now, ShelfOptions options, ShelfWeightAnalyzer analyzer)
    {
        var shelf = row.Shelf;
        var hasWeightDrift = shelf.Status == ShelfStatus.Active
            && shelf.VariantId.HasValue
            && row.UnitWeightG.HasValue
            && !analyzer.MatchesExpectedTotalWeight(
                shelf.CurrentWeightG, shelf.EstimatedQuantity, row.UnitWeightG.Value, row.WeightTolerancePercent);
        return new ShelfSummaryResponse(shelf.Id, shelf.Label, StatusName(shelf.Status), shelf.VariantId, row.Barcode,
            row.ProductNameAr, row.ProductNameEn, row.UnitWeightG, shelf.CurrentWeightG, shelf.EstimatedQuantity,
            shelf.LowStockThreshold, shelf.BatteryPct, shelf.SwVersion, shelf.LastSeenAt, shelf.LastMovementSequence,
            shelf.LastMovementSequence + 1, row.PendingPickupCount, row.OverduePickupCount, row.OpenAttentionCount,
            shelf.LastSeenAt.HasValue && shelf.LastSeenAt.Value >= now.AddSeconds(-options.OfflineThresholdSeconds),
            IsLowStock(shelf), hasWeightDrift);
    }

    private async Task<ShelfTelemetryResponse> ApplyTelemetryAsync(
        Shelf shelf, UpdateShelfTelemetryRequest request, CancellationToken ct)
    {
        var now = Now();
        var opts = options.Value;
        var resolved = new List<ShelfMovement>();
        var previousStatus = shelf.Status;
        var previousWeightG = shelf.CurrentWeightG;
        var previousQuantity = shelf.EstimatedQuantity;

        if (request.BatteryPct is not null) shelf.BatteryPct = request.BatteryPct;
        if (request.SwVersion is not null) shelf.SwVersion = request.SwVersion;
        // وضع التزويد (Restocking) يغلقه الموظف فقط؛ التليمتري الدوري لا يخرج الرف منه.
        if (request.Status is not null && shelf.Status != ShelfStatus.Restocking)
            shelf.Status = request.Status.Value;
        if (request.CurrentWeightG.HasValue)
            shelf.CurrentWeightG = request.CurrentWeightG.Value;

        var shouldAlertDrift = false;
        var driftDeltaG = 0;
        if (shelf.VariantId.HasValue
            && (request.CurrentWeightG.HasValue || (previousStatus != ShelfStatus.Active && shelf.Status == ShelfStatus.Active)))
        {
            var variant = await RequireVariantWeightAsync(shelf.VariantId.Value, ct);
            if (request.CurrentWeightG.HasValue
                && ((shelf.LastMovementSequence == 0 && shelf.EstimatedQuantity == 0 && shelf.CurrentWeightG > 0)
                    || shelf.Status == ShelfStatus.Restocking))
            {
                shelf.EstimatedQuantity = analyzer.QuantityFromWeight(shelf.CurrentWeightG, variant.WeightG);
            }

            if (shelf.Status == ShelfStatus.Active)
            {
                var matchesNow = analyzer.MatchesExpectedTotalWeight(
                    shelf.CurrentWeightG, shelf.EstimatedQuantity, variant.WeightG, variant.TolerancePercent);
                if (matchesNow)
                {
                    if (request.CurrentWeightG.HasValue)
                        resolved.AddRange(await ResolveAttentionAsync(shelf.Id, now, ct));
                }
                else
                {
                    var wasDriftedBefore = previousStatus == ShelfStatus.Active
                        && !analyzer.MatchesExpectedTotalWeight(
                            previousWeightG, previousQuantity, variant.WeightG, variant.TolerancePercent);
                    var expectedWeightG = (long)shelf.EstimatedQuantity * variant.WeightG;
                    driftDeltaG = (int)Math.Clamp(shelf.CurrentWeightG - expectedWeightG, int.MinValue, int.MaxValue);
                    if (!wasDriftedBefore && !await shelves.HasOpenAttentionAsync(shelf.Id, ct))
                    {
                        shouldAlertDrift = true;
                        logger.LogWarning(
                            "Shelf {ShelfId} telemetry weight drift: reported {ReportedWeightG}g, expected ~{ExpectedWeightG}g for {EstimatedQuantity} units.",
                            shelf.Id, shelf.CurrentWeightG, expectedWeightG, shelf.EstimatedQuantity);
                    }
                }
            }
        }
        shelf.LastSeenAt = now;

        var isLowBattery = shelf.BatteryPct.HasValue && shelf.BatteryPct.Value <= opts.LowBatteryThresholdPct;
        var shouldAlertBattery = isLowBattery && !shelf.LowBatteryAlertActive;
        if (isLowBattery)
            shelf.LowBatteryAlertActive = true;
        else if (shelf.BatteryPct.HasValue && shelf.BatteryPct.Value > opts.AlertBatteryThresholdPct)
            shelf.LowBatteryAlertActive = false;

        var isLowStock = IsLowStock(shelf);
        var shouldAlertStock = isLowStock && !shelf.LowStockAlertActive;
        shelf.LowStockAlertActive = isLowStock;

        await shelves.SaveChangesAsync(ct);
        presenceTracker?.MarkOnline(HardwareDeviceKind.Shelf, shelf.Id);

        var summary = await PublishShelfAsync(shelf.Id, resolved, ct);
        var alertTasks = new List<Task>(3);
        if (shouldAlertBattery)
            alertTasks.Add(notifications.NotifyLowShelfBatteryAsync(shelf.Id, shelf.BatteryPct!.Value, ct));
        if (shouldAlertStock)
            alertTasks.Add(notifications.NotifyLowShelfStockAsync(shelf.Id, shelf.Label, shelf.VariantId!.Value,
                shelf.EstimatedQuantity, shelf.LowStockThreshold, ct));
        if (shouldAlertDrift)
            alertTasks.Add(notifications.NotifyShelfAnomalyAsync(shelf.Id, shelf.Label,
                nameof(ShelfMovementType.Anomaly), driftDeltaG, "TELEMETRY_WEIGHT_DRIFT", ct));
        if (alertTasks.Count > 0) await Task.WhenAll(alertTasks);

        var interval = shelf.Status == ShelfStatus.Disabled
            || (shelf.BatteryPct.HasValue && shelf.BatteryPct.Value <= opts.AlertBatteryThresholdPct)
            ? opts.AlertTelemetryIntervalSeconds : opts.DefaultTelemetryIntervalSeconds;
        return new ShelfTelemetryResponse(shelf.Id, StatusName(shelf.Status), shelf.CurrentWeightG,
            shelf.EstimatedQuantity, shelf.BatteryPct, interval, now, summary.HasWeightDrift);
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

    private async Task<ShelfVariantWeightInfo> RequireVariantWeightAsync(Guid variantId, CancellationToken ct) =>
        await shelves.GetVariantWeightAndToleranceAsync(variantId, ct) ?? throw new NotFoundException("Variant", variantId);

    private async Task<ShelfSummaryResponse> SummaryAsync(string shelfId, CancellationToken ct)
    {
        var now = Now();
        var row = await shelves.GetSummaryProjectionAsync(shelfId, OverdueCutoff(now), ct)
            ?? throw new NotFoundException("Shelf", shelfId);
        return ToSummary(row, now, options.Value, analyzer);
    }

    private async Task<ShelfSummaryResponse> PublishShelfAsync(string shelfId, IReadOnlyList<ShelfMovement> resolved, CancellationToken ct)
    {
        var summary = await SummaryAsync(shelfId, ct);
        var now = Now();
        var opts = options.Value;
        var tasks = new List<Task>(1 + resolved.Count)
        {
            notifications.NotifyShelfUpdatedAsync(summary, ct)
        };
        foreach (var movement in resolved)
            tasks.Add(notifications.NotifyShelfMovementUpdatedAsync(ToMovementResponse(movement, now, opts), ct));
        await Task.WhenAll(tasks);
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
        var variant = await RequireVariantWeightAsync(shelf.VariantId.Value, ct);
        shelf.EstimatedQuantity = analyzer.QuantityFromWeight(shelf.CurrentWeightG, variant.WeightG);
    }

    private async Task<IReadOnlyList<ShelfMovement>> ResolveAttentionAsync(string shelfId, DateTime now, CancellationToken ct)
    {
        var open = await shelves.GetOpenAttentionMovementsForShelfAsync(shelfId, ct: ct);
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
