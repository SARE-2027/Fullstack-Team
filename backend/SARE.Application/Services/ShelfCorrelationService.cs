using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SARE.Application.Common;
using SARE.Application.Common.Interfaces;
using SARE.Domain.Cart;
using SARE.Domain.Enums;

namespace SARE.Application.Services;

// ربط سحوبات الرف بدخول الكارت للمتابعة فقط؛ قرار الفاتورة والوزن في الكارت لا يتأثر به.
public sealed class ShelfCorrelationService(
    IShelfRepository shelves,
    IShelfNotificationService notifications,
    IOptions<ShelfOptions> options,
    TimeProvider time,
    ILogger<ShelfCorrelationService> logger) : IShelfCorrelationService
{
    public async Task CorrelateCartMovementAsync(Guid sessionId, CartMovement movement, CancellationToken ct = default)
    {
        // السكان لا يدخل هنا؛ فقط الدخول المعتمد (أو تأكيد وضع قطعة ممسوحة) داخل السلة.
        var entered = movement.Items
            .Where(item => item.Action == CartItemAction.Enter && item.Outcome == CartItemOutcome.Accepted
                && (item.Effect is CartItemEffect.Added or CartItemEffect.PlacementConfirmed) && item.VariantId.HasValue)
            .GroupBy(item => item.VariantId!.Value)
            .ToDictionary(group => group.Key, group => group.Count());
        if (entered.Count == 0) return;

        try
        {
            var now = time.GetUtcNow().UtcDateTime;
            var cutoff = now.AddSeconds(-options.Value.CorrelationWindowSeconds);
            var pickups = await shelves.GetOpenPendingPickupsByVariantsAsync(entered.Keys.ToArray(), cutoff, ct);
            var touched = new List<ShelfMovement>();
            foreach (var (variantId, count) in entered)
            {
                var remaining = count;
                foreach (var pickup in pickups.Where(pickup => pickup.VariantId == variantId))
                {
                    if (remaining <= 0) break;
                    var take = Math.Min(pickup.RemainingQuantity, remaining);
                    pickup.RemainingQuantity -= take;
                    remaining -= take;
                    pickup.IsMatched = true;
                    pickup.MatchedSessionId = sessionId;
                    pickup.MatchedCartMovementId = movement.Id;
                    if (pickup.RemainingQuantity == 0)
                    {
                        pickup.ResolutionStatus = ShelfMovementStatus.MatchedToCart;
                        pickup.ResolvedAtUtc = now;
                    }
                    touched.Add(pickup);
                }
            }
            if (touched.Count == 0) return;
            await shelves.SaveChangesAsync(ct);

            foreach (var shelfId in touched.Select(pickup => pickup.ShelfId).Distinct())
            {
                var row = await shelves.GetSummaryProjectionAsync(shelfId, cutoff, ct);
                if (row is not null)
                    await notifications.NotifyShelfUpdatedAsync(ShelfService.ToSummary(row, now, options.Value), ct);
            }
            foreach (var pickup in touched)
                await notifications.NotifyShelfMovementUpdatedAsync(ShelfService.ToMovementResponse(pickup, now, options.Value), ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // الربط للمتابعة فقط، وحركة الكارت محفوظة بالفعل؛ لا نفشلها بسبب الرف.
            logger.LogWarning(exception, "Shelf correlation failed for cart movement {MovementId}.", movement.Id);
        }
    }
}
