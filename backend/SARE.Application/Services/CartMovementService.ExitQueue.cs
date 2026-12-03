using SARE.Application.DTOs.Cart;
using SARE.Domain.Cart;
using SARE.Domain.Enums;

namespace SARE.Application.Services;

public sealed partial class CartMovementService
{
    private static void ResolveExitQueue(Session session, List<CartMovement> reports,
        List<SessionItem> invoice, CartMovement decision, DateTime now, bool allowUniqueWithPending = false)
    {
        while (session.BasketState != BasketState.NeedsStaff && CartExitQueue.First(reports) is { } head)
        {
            var matches = CartExitQueue.Find(invoice, head, reports);
            var selected = matches.Choices.Count == 1
                ? invoice.Where(item => matches.Choices[0].SessionItemIds.Contains(item.Id)).ToList() : [];
            if (matches.PendingOnly)
                SettleExit(session, head, [], reports, decision, "PENDING_WEIGHT_REMOVED", now);
            else if (matches.Complete && matches.Choices.Count == 1
                && (head.ExitPendingWeightG == 0 && head.ExitPendingUncertaintyG == 0 || allowUniqueWithPending
                    || head.UnconfirmedExitWeightG!.Value > (long)head.ExitPendingWeightG
                        + head.ExitPendingUncertaintyG + head.ExitWeightUncertaintyG
                        && CartExitQueue.IsKnownInvoiceExit(selected, head)))
            {
                // نحسم التفسير الوحيد المسموح الآن، وبنفس ترتيب الطابور.
                SettleExit(session, head, selected, reports, decision, "UNIQUE_WEIGHT_MATCH", now);
            }
            else
            {
                if (matches.Complete && matches.Choices.Count == 0)
                {
                    session.BasketState = BasketState.NeedsStaff;
                    session.StaffRequestedAt ??= now;
                    session.StaffRequestReason = decision.ReasonCode = head.ReasonCode = "NO_EXIT_MATCH";
                }
                break; // ننتظر إجابة أول سؤال فقط؛ لا نحسم سؤالًا متأخرًا قبله.
            }
        }
        RefreshBasketState(session, reports, invoice, decision, now);
    }

    private static void SettleExit(Session session, CartMovement report, IReadOnlyList<SessionItem> selected,
        List<CartMovement> reports, CartMovement decision, string reason, DateTime now)
    {
        var isKnownInvoiceExit = CartExitQueue.IsKnownInvoiceExit(selected, report);
        var rawPendingConsumed = CartExitQueue.RawPendingConsumed(selected, report);
        var range = CartWeightPolicy.Sum(selected.Select(CartMovementProcessor.UnitRange));
        var uncertainty = CartExitQueue.SettlementUncertainty(selected, report);

        foreach (var item in selected)
        {
            CartMovementProcessor.RemoveUnit(item, now);
            decision.Items.Add(new CartMovementItem
            {
                Id = Guid.NewGuid(), MovementId = decision.Id, Position = decision.Items.Count,
                Action = CartItemAction.Exit, Source = CartItemSource.Manual,
                Outcome = CartItemOutcome.Accepted, Effect = CartItemEffect.Removed,
                SessionItemId = item.Id, VariantId = item.VariantId, DetectedBarcode = item.Barcode,
                UnitPriceMinor = item.UnitPriceMinor, ExpectedWeightG = item.ExpectedWeightG,
                WeightTolerancePercent = item.WeightTolerancePercent, ReasonCode = reason
            });
        }

        // Exact interval subtraction on the session's Pending interval [deltaMin, deltaMax]:
        // removes [minRemoved, maxRemoved] bounded by the report's causal Pending headroom so an older
        // zero-Pending exit never leaks uncertainty into Pending mass added after that exit.
        var deltaMin = Math.Max(0L, (long)session.PendingWeightG - session.PendingWeightUncertaintyG);
        var deltaMax = (long)session.PendingWeightG + session.PendingWeightUncertaintyG;
        var reportPendingMax = (long)report.ExitPendingWeightG + report.ExitPendingUncertaintyG;
        var minRemoved = isKnownInvoiceExit ? 0L
            : Math.Min(reportPendingMax,
                Math.Max(0L, (long)report.UnconfirmedExitWeightG!.Value - report.ExitWeightUncertaintyG - range.Max));
        var maxRemoved = Math.Min(reportPendingMax,
            Math.Max(0L, (long)report.UnconfirmedExitWeightG!.Value + report.ExitWeightUncertaintyG - range.Min));
        var nextLow = Math.Max(0L, deltaMin - maxRemoved);
        var nextHigh = Math.Max(0L, deltaMax - minRemoved);
        if (nextLow != deltaMin || nextHigh != deltaMax)
            (session.PendingWeightG, session.PendingWeightUncertaintyG) = CompressInterval(nextLow, nextHigh);

        // الأسئلة اللاحقة كانت تحتوي الرصيد الأقدم؛ نطرح المستهلك الفعلي مع الحفاظ على رتابة الحد الأعلى (لا تضخم للمعلق).
        foreach (var later in reports.Where(item => CartExitQueue.IsOpen(item) && item.Sequence > report.Sequence))
        {
            (later.ExitPendingWeightG, later.ExitPendingUncertaintyG) = CartExitQueue.PropagatePendingToLater(
                later.ExitPendingWeightG, later.ExitPendingUncertaintyG, rawPendingConsumed, uncertainty);
        }
        foreach (var observation in report.Items.Where(item => item.Action == CartItemAction.Exit && item.Effect == CartItemEffect.None))
        {
            observation.Outcome = CartItemOutcome.Accepted;
            observation.Effect = selected.Count == 0 ? CartItemEffect.PendingRemoved : CartItemEffect.NoChange;
        }
        report.Status = report.Id == decision.Id ? CartMovementStatus.Accepted : CartMovementStatus.Cancelled;
        report.ReasonCode = reason;
        report.ResolvedByMovementId = report.Id == decision.Id ? null : decision.Id;
        if (report.Id == decision.Id) report.UnconfirmedExitWeightG = null;
    }

    private static void RefreshBasketState(Session session, List<CartMovement> reports,
        IReadOnlyList<SessionItem> invoice, CartMovement decision, DateTime now)
    {
        if (session.BasketState == BasketState.NeedsStaff) return;

        var hasOpenExit = reports.Any(CartExitQueue.IsOpen);
        var inside = invoice.Where(item => item.RemovedAt == null && item.BasketPresence == BasketPresence.Inside).ToList();

        // 1D Interval Observer (bounded-error Kalman measurement update):
        // When no exit question is open, BasketWeightG strictly obeys O = W_known + W_unknown.
        // Intersecting the cumulative delta interval I_delta with the absolute scale interval I_scale
        // eliminates stale uncertainty from exited items and catches underweight/contradictory baskets immediately.
        if (!hasOpenExit && session.BasketWeightG is { } observed && inside.All(item => item.ExpectedWeightG.HasValue))
        {
            var range = CartWeightPolicy.Sum(inside.Select(CartMovementProcessor.UnitRange));
            if (observed < range.Min)
            {
                session.BasketState = BasketState.NeedsStaff;
                session.StaffRequestedAt ??= now;
                session.StaffRequestReason = decision.ReasonCode = "BASKET_WEIGHT_MISMATCH";
                return;
            }

            if (session.PendingWeightG > 0)
            {
                var deltaMin = Math.Max(0L, (long)session.PendingWeightG - session.PendingWeightUncertaintyG);
                var deltaMax = (long)session.PendingWeightG + session.PendingWeightUncertaintyG;
                var scaleMin = Math.Max(0L, observed - range.Max);
                var scaleMax = observed - range.Min;

                var low = Math.Max(deltaMin, scaleMin);
                var high = Math.Min(deltaMax, scaleMax);
                if (low > high)
                {
                    session.BasketState = BasketState.NeedsStaff;
                    session.StaffRequestedAt ??= now;
                    session.StaffRequestReason = decision.ReasonCode = "BASKET_WEIGHT_MISMATCH";
                    return;
                }

                // Only re-center when the absolute scale actually tightens the delta interval
                // (preserving the nominal delta point estimate when both bounds already match).
                if (low > deltaMin || high < deltaMax)
                    (session.PendingWeightG, session.PendingWeightUncertaintyG) = CompressInterval(low, high);
            }
            else if (observed > range.Max)
            {
                // نفاد التقدير لا يمحو كتلة ما زالت على الميزان؛ نثبت المتبقي كمعلق دون عدد أو سعر.
                var knownWeight = inside.Sum(item => (long)item.ExpectedWeightG!.Value);
                session.PendingWeightG = (int)(observed - knownWeight);
                session.PendingWeightUncertaintyG = (int)Math.Min(1_000_000, range.Max - knownWeight);
                session.BasketState = BasketState.Pending;
                decision.Status = CartMovementStatus.NeedsConfirmation;
                decision.ReasonCode = "UNIDENTIFIED_WEIGHT";
                return;
            }
        }

        session.BasketState = session.PendingWeightG > 0 || hasOpenExit
            ? BasketState.Pending : BasketState.Verified;
        if (session.BasketState != BasketState.Verified) return;

        foreach (var report in reports.Where(item => item.Status == CartMovementStatus.NeedsConfirmation))
        {
            CancelUnresolved(report, "RESOLVED_BY_EXIT");
            report.ResolvedByMovementId = decision.Id;
        }
        // If the current movement itself added Pending mass that the interval observer immediately
        // proved to be 0g (Verified), close it too so no zombie NeedsConfirmation deadlocks checkout.
        if (decision.Status == CartMovementStatus.NeedsConfirmation && !decision.UnconfirmedExitWeightG.HasValue)
        {
            foreach (var item in decision.Items.Where(item => item.Outcome == CartItemOutcome.Unknown))
            {
                item.Outcome = CartItemOutcome.Rejected;
                item.Effect = CartItemEffect.NoChange;
                item.ReasonCode = "RESOLVED_BY_EXIT";
            }
            decision.Status = decision.Items.Any(item => item.Outcome == CartItemOutcome.Accepted)
                ? CartMovementStatus.Accepted
                : CartMovementStatus.Cancelled;
            decision.ReasonCode = "RESOLVED_BY_EXIT";
        }
    }

    // Zero-drift symmetric compression of [low, high]: for high >= 2, floor midpoint guarantees
    // pending + uncertainty == high (zero upward drift) while max(0, pending - uncertainty) <= low.
    // For [0, 1], returns (1, 1) so non-zero Pending never rounds down to 0 and stabilizes at [0, 2].
    private static (int PendingWeightG, int PendingUncertaintyG) CompressInterval(long low, long high)
    {
        if (high <= 0) return (0, 0);
        if (low == 0 && high == 1) return (1, 1);
        var pending = (int)((low + high) / 2);
        var uncertainty = (int)Math.Min(1_000_000L, high - pending);
        return (pending, uncertainty);
    }
}
