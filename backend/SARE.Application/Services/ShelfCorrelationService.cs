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
    IShelfCorrelationQueue queue,
    ShelfWeightAnalyzer analyzer,
    IOptions<ShelfOptions> options,
    TimeProvider time,
    ILogger<ShelfCorrelationService> logger) : IShelfCorrelationService
{
    private const int MaxConcurrencyAttempts = 3;

    public async Task CorrelateCartMovementAsync(Guid sessionId, CartMovement movement, CancellationToken ct = default)
    {
        // حركات الجرد تعيد بناء الفاتورة القديمة بالكامل ولا تمثل سحبًا لحظيًا من الرف.
        if (movement.AuditId.HasValue) return;

        // السكان لا يدخل هنا؛ فقط الدخول المعتمد (أو تأكيد وضع قطعة ممسوحة) داخل السلة.
        var entered = movement.Items
            .Where(item => item.Action == CartItemAction.Enter && item.Outcome == CartItemOutcome.Accepted
                && (item.Effect is CartItemEffect.Added or CartItemEffect.PlacementConfirmed) && item.VariantId.HasValue)
            .GroupBy(item => item.VariantId!.Value)
            .ToDictionary(group => group.Key, group => group.Count());
        if (entered.Count == 0) return;

        var workItem = new ShelfCorrelationWorkItem(sessionId, movement.Id, entered);
        if (options.Value.UseBackgroundCorrelation)
        {
            queue.TryEnqueue(workItem);
            return;
        }

        await ProcessWorkItemAsync(workItem, ct);
    }

    public async Task ProcessWorkItemAsync(ShelfCorrelationWorkItem item, CancellationToken ct = default)
    {
        if (item.EnteredVariants.Count == 0) return;

        try
        {
            var variantIds = item.EnteredVariants.Keys.ToArray();
            DateTime now = default;
            DateTime cutoff = default;
            List<ShelfMovement>? touched = null;

            for (var attempt = 0; attempt < MaxConcurrencyAttempts; attempt++)
            {
                now = time.GetUtcNow().UtcDateTime;
                cutoff = now.AddSeconds(-options.Value.CorrelationWindowSeconds);
                var pickups = await shelves.GetOpenPendingPickupsByVariantsAsync(variantIds, cutoff, ct);
                var candidateTouched = new List<ShelfMovement>();

                foreach (var (variantId, count) in item.EnteredVariants)
                {
                    var remaining = count;
                    foreach (var pickup in pickups.Where(pickup => pickup.VariantId == variantId))
                    {
                        if (remaining <= 0) break;
                        var take = Math.Min(pickup.RemainingQuantity, remaining);
                        if (take <= 0) continue;

                        pickup.RemainingQuantity -= take;
                        remaining -= take;
                        pickup.IsMatched = true;
                        pickup.MatchedSessionId = item.SessionId;
                        pickup.MatchedCartMovementId = item.CartMovementId;
                        if (pickup.RemainingQuantity == 0)
                        {
                            pickup.ResolutionStatus = ShelfMovementStatus.MatchedToCart;
                            pickup.ResolvedAtUtc = now;
                        }

                        var match = new ShelfMovementMatch
                        {
                            Id = Guid.NewGuid(),
                            ShelfMovementId = pickup.Id,
                            SessionId = item.SessionId,
                            CartMovementId = item.CartMovementId,
                            Quantity = take,
                            MatchedAtUtc = now
                        };
                        shelves.AddMovementMatch(match);
                        if (pickup.Matches.All(existing => existing.Id != match.Id))
                            pickup.Matches.Add(match);
                        candidateTouched.Add(pickup);
                    }
                }

                if (candidateTouched.Count == 0) return;

                if (await shelves.TrySaveCorrelationChangesAsync(ct))
                {
                    touched = candidateTouched;
                    break;
                }

                if (attempt < MaxConcurrencyAttempts - 1)
                {
                    logger.LogDebug(
                        "Concurrency conflict while correlating cart movement {MovementId}, retrying attempt {Attempt}.",
                        item.CartMovementId, attempt + 2);
                }
            }

            if (touched is null || touched.Count == 0) return;

            var opts = options.Value;
            var affectedShelfIds = touched.Select(pickup => pickup.ShelfId).Distinct().ToArray();
            var summaries = await shelves.GetSummaryProjectionsByIdsAsync(affectedShelfIds, cutoff, ct);

            var notifyTasks = new List<Task>(summaries.Count + touched.Count);
            foreach (var row in summaries)
                notifyTasks.Add(notifications.NotifyShelfUpdatedAsync(ShelfService.ToSummary(row, now, opts, analyzer), ct));
            foreach (var pickup in touched)
                notifyTasks.Add(notifications.NotifyShelfMovementUpdatedAsync(ShelfService.ToMovementResponse(pickup, now, opts), ct));

            await Task.WhenAll(notifyTasks);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // الربط للمتابعة فقط، وحركة الكارت محفوظة بالفعل؛ لا نفشلها بسبب الرف.
            logger.LogWarning(exception, "Shelf correlation failed for cart movement {MovementId}.", item.CartMovementId);
        }
    }
}
