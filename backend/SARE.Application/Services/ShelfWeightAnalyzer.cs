using Microsoft.Extensions.Options;
using SARE.Application.Common;
using SARE.Domain.Enums;

namespace SARE.Application.Services;

public sealed record ShelfAnalysis(
    ShelfMovementType MovementType, ShelfMovementStatus Status, int EstimatedQuantityDelta,
    int RemainingQuantity, int NewEstimatedQuantity, string? ReasonCode, bool ClearsOpenAttention);

// تحليل وزن الرف باستخدام نفس سياسة السماحية الخاصة بالمنتج/الكارت (CartWeightPolicy) مع سقف نصف وزن القطعة.
public sealed class ShelfWeightAnalyzer(IOptions<CartMovementOptions> cartOptions)
{
    private readonly CartWeightPolicy _weightPolicy = new(cartOptions);

    // سماحية k قطعة تعتمد على نسبة المنتج (أو النسبة العامة في CartMovementOptions)، بحد أقصى أقل من نصف وزن القطعة.
    public int EffectiveTolerance(int quantity, int unitWeightG, decimal? productTolerancePercent)
    {
        if (quantity <= 0 || unitWeightG <= 0) return 0;
        var percent = _weightPolicy.ResolvePercent(productTolerancePercent);
        var unitAllowance = CartWeightRange.For(unitWeightG, percent).Max - unitWeightG;
        var maxSafe = Math.Max(0, (unitWeightG - 1) / 2);
        return (int)Math.Min((long)quantity * unitAllowance, maxSafe);
    }

    public bool MatchesExpectedTotalWeight(int actualWeightG, int expectedQuantity, int unitWeightG, decimal? productTolerancePercent)
    {
        var expected = (long)Math.Max(0, expectedQuantity) * unitWeightG;
        var tolerance = EffectiveTolerance(Math.Max(1, expectedQuantity), unitWeightG, productTolerancePercent);
        return Math.Abs(actualWeightG - expected) <= tolerance;
    }

    public int QuantityFromWeight(int weightG, int unitWeightG) =>
        unitWeightG <= 0 ? 0 : Math.Max(0, (int)Math.Round((double)weightG / unitWeightG, MidpointRounding.AwayFromZero));

    public ShelfAnalysis Analyze(int weightBeforeG, int weightAfterG, int unitWeightG, decimal? productTolerancePercent,
        ShelfStatus status, int currentEstimatedQuantity, bool hasOpenAttention)
    {
        var delta = weightAfterG - weightBeforeG;
        var absDelta = Math.Abs(delta);
        var k = unitWeightG <= 0 ? 0
            : (int)Math.Round((double)absDelta / unitWeightG, MidpointRounding.AwayFromZero);
        var matched = k >= 1 && Math.Abs(absDelta - (long)k * unitWeightG)
            <= EffectiveTolerance(k, unitWeightG, productTolerancePercent);

        if (status == ShelfStatus.Restocking)
        {
            var quantity = Math.Max(1, k);
            return new(ShelfMovementType.Restock, ShelfMovementStatus.Resolved, delta > 0 ? quantity : -quantity, 0,
                QuantityFromWeight(weightAfterG, unitWeightG), matched ? null : "RESTOCK_WEIGHT_ESTIMATED", true);
        }

        // الجسم الغريب أو الشذوذ يُغلق تلقائيًا عندما يعود الوزن إلى المتوقع للمخزون الحالي.
        if (hasOpenAttention && !matched
            && MatchesExpectedTotalWeight(weightAfterG, currentEstimatedQuantity, unitWeightG, productTolerancePercent))
            return new(ShelfMovementType.Anomaly, ShelfMovementStatus.Resolved, 0, 0,
                currentEstimatedQuantity, "ANOMALY_CLEARED", true);

        if (delta < 0)
        {
            if (!matched)
                return new(ShelfMovementType.Anomaly, ShelfMovementStatus.RequiresAttention, 0, 0,
                    currentEstimatedQuantity, "WEIGHT_MISMATCH", false);
            var remaining = Math.Max(0, currentEstimatedQuantity - k);
            return new(ShelfMovementType.Pickup, ShelfMovementStatus.Pending, -k, k, remaining, null,
                hasOpenAttention && MatchesExpectedTotalWeight(weightAfterG, remaining, unitWeightG, productTolerancePercent));
        }

        if (!matched)
            return new(ShelfMovementType.ForeignObject, ShelfMovementStatus.RequiresAttention, 0, 0,
                currentEstimatedQuantity, "FOREIGN_OBJECT", false);
        var returned = currentEstimatedQuantity + k;
        return new(ShelfMovementType.Return, ShelfMovementStatus.Resolved, k, 0, returned, null,
            hasOpenAttention && MatchesExpectedTotalWeight(weightAfterG, returned, unitWeightG, productTolerancePercent));
    }
}
