using SARE.Application.DTOs.Cart;
using SARE.Domain.Cart;
using SARE.Domain.Enums;

namespace SARE.Application.Services;

// نفس قواعد الاختيار للرد وللحسم؛ الأسئلة لا تستخدم قطعًا دخلت بعد حركتها.
public static class CartExitQueue
{
    public static bool IsOpen(CartMovement report) => report.Status == CartMovementStatus.NeedsConfirmation
        && report.UnconfirmedExitWeightG.HasValue;

    public static CartMovement? First(IEnumerable<CartMovement> reports) => reports.Where(IsOpen)
        .OrderBy(report => report.Sequence).FirstOrDefault();

    public static List<SessionItem> Eligible(IEnumerable<SessionItem> invoice, CartMovement report) => invoice
        .Where(item => item.RemovedAt == null && item.BasketPresence == BasketPresence.Inside
            && item.PlacementSequence < report.Sequence).ToList();

    public static bool SelectionMatchesIdentification(IReadOnlyList<SessionItem> selected, CartMovement report)
    {
        var identified = IdentifiedExits(report);
        var remaining = selected.ToList();
        long identifiedPendingMinimum = 0;
        var hasPending = report.ExitPendingWeightG > 0 || report.ExitPendingUncertaintyG > 0;
        var knownRange = new CartWeightRange(0, 0);
        foreach (var observation in identified.OrderByDescending(item => item.TargetSessionItemId.HasValue))
        {
            var unit = remaining.FirstOrDefault(item => item.Barcode == observation.DetectedBarcode
                && (!observation.TargetSessionItemId.HasValue || item.Id == observation.TargetSessionItemId));
            if (unit is not null)
            {
                remaining.Remove(unit);
                knownRange += CartMovementProcessor.UnitRange(unit);
            }
            else if (observation.TargetSessionItemId.HasValue || !hasPending) return false;
            else
            {
                var observationRange = CartWeightRange.For(observation.ExpectedWeightG, observation.WeightTolerancePercent);
                identifiedPendingMinimum += observationRange.Min;
                knownRange += observationRange;
            }
        }

        // لو كل الخروج معروف ووزنه مفسَّر، لا نعرض أصنافًا أخرى لمجرد تساوي وزنها.
        if (identified.Count > 0 && identified.Count == OpenExitObservations(report).Count
            && knownRange.Expand(report.ExitWeightUncertaintyG).Contains(report.UnconfirmedExitWeightG!.Value)
            && remaining.Count > 0)
            return false;

        // أي جزء معلوم لم نخصمه من الفاتورة يجب أن تتسع له كتلة المعلق الخارجة فعليًا.
        var invoiceRange = CartWeightPolicy.Sum(selected.Select(CartMovementProcessor.UnitRange));
        var remainingExitMaximum = (long)report.UnconfirmedExitWeightG!.Value + report.ExitWeightUncertaintyG - invoiceRange.Min;
        return identifiedPendingMinimum <= Math.Min(remainingExitMaximum,
            hasPending ? (long)report.ExitPendingWeightG + report.ExitPendingUncertaintyG : 0);
    }

    public static bool IsKnownInvoiceExit(IReadOnlyList<SessionItem> selected, CartMovement report)
    {
        var identified = IdentifiedExits(report);
        if (identified.Count == 0 || identified.Count != OpenExitObservations(report).Count || selected.Count != identified.Count)
            return false;
        var remaining = selected.ToList();
        foreach (var observation in identified.OrderByDescending(item => item.TargetSessionItemId.HasValue))
        {
            var unit = remaining.FirstOrDefault(item => item.Barcode == observation.DetectedBarcode
                && (!observation.TargetSessionItemId.HasValue || item.Id == observation.TargetSessionItemId));
            if (unit is null) return false;
            remaining.Remove(unit);
        }
        return CartWeightPolicy.Sum(selected.Select(CartMovementProcessor.UnitRange))
            .Expand(report.ExitWeightUncertaintyG).Contains(report.UnconfirmedExitWeightG!.Value);
    }

    public static int PendingPart(IReadOnlyList<SessionItem> selected, CartMovement report)
    {
        // خروج الصنف المعروف المطابق لا يستهلك المعلق بسبب فرق عبوة داخل السماحية.
        if (IsKnownInvoiceExit(selected, report)) return 0;
        var maxPending = (long)report.ExitPendingWeightG + report.ExitPendingUncertaintyG;
        return (int)Math.Clamp(report.UnconfirmedExitWeightG!.Value
            - selected.Sum(item => (long)item.ExpectedWeightG!.Value), 0L, maxPending);
    }

    public static long RawPendingConsumed(IReadOnlyList<SessionItem> selected, CartMovement report)
    {
        if (IsKnownInvoiceExit(selected, report)) return 0;
        var maxPending = (long)report.ExitPendingWeightG + report.ExitPendingUncertaintyG;
        return Math.Clamp(report.UnconfirmedExitWeightG!.Value
            - selected.Sum(item => (long)item.ExpectedWeightG!.Value), 0L, maxPending);
    }

    public static (int PendingWeightG, int PendingUncertaintyG) PropagatePendingToLater(
        int laterPendingWeightG, int laterPendingUncertaintyG, long rawPendingConsumed, int settlementUncertainty)
    {
        // Removing items can never increase maximum remaining Pending headroom (nextMax <= currentMax).
        var currentMax = (long)laterPendingWeightG + laterPendingUncertaintyG;
        var minConsumed = Math.Max(0L, rawPendingConsumed - settlementUncertainty);
        var nextMax = Math.Max(0L, currentMax - minConsumed);
        var nextPending = (int)Math.Max(0L, laterPendingWeightG - rawPendingConsumed);
        var nextUncertainty = (int)Math.Clamp(nextMax - nextPending, 0L, 1_000_000L);
        return (nextPending, nextUncertainty);
    }

    public static int SettlementUncertainty(IReadOnlyList<SessionItem> selected, CartMovement report)
    {
        if (IsKnownInvoiceExit(selected, report)) return 0;
        var invoiceWeight = selected.Sum(item => (long)item.ExpectedWeightG!.Value);
        var range = CartWeightPolicy.Sum(selected.Select(CartMovementProcessor.UnitRange));
        var packageUncertainty = Math.Max(Math.Abs(range.Min - invoiceWeight), Math.Abs(range.Max - invoiceWeight));
        return (int)Math.Min(1_000_000L, (long)report.ExitWeightUncertaintyG + packageUncertainty);
    }

    private static List<CartMovementItem> OpenExitObservations(CartMovement report) => report.Items
        .Where(item => item.Action == CartItemAction.Exit && item.Effect == CartItemEffect.None).ToList();

    private static List<CartMovementItem> IdentifiedExits(CartMovement report) => report.Items
        .Where(item => item.Action == CartItemAction.Exit && item.Effect == CartItemEffect.None && item.VariantId.HasValue
            && item.ReasonCode is null or "WEIGHT_SUPPORTED" or "INVOICE_OR_PENDING").ToList();

    public static bool SelectionLeavesLaterEvidence(IEnumerable<SessionItem> invoice, CartMovement report,
        IReadOnlyList<SessionItem> selected, IEnumerable<CartMovement> queue,
        bool checkPendingDepletion = true)
    {
        var rawPendingConsumed = checkPendingDepletion ? RawPendingConsumed(selected, report) : 0L;
        var propagatedUncertainty = checkPendingDepletion ? SettlementUncertainty(selected, report) : 0;
        var remaining = invoice.Where(item => item.RemovedAt == null && item.BasketPresence == BasketPresence.Inside
            && !selected.Any(unit => unit.Id == item.Id)).ToList();
        var requiredCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var later in queue.Where(item => IsOpen(item) && item.Sequence > report.Sequence).OrderBy(item => item.Sequence))
        {
            var (laterPending, laterPendingUncertainty) = PropagatePendingToLater(
                later.ExitPendingWeightG, later.ExitPendingUncertaintyG, rawPendingConsumed, propagatedUncertainty);
            var laterHasPending = laterPending > 0 || laterPendingUncertainty > 0;
            var laterPendingMax = (laterHasPending ? (long)laterPending + laterPendingUncertainty : 0L)
                + later.ExitWeightUncertaintyG;
            var laterMatchedIds = new HashSet<Guid>();
            long unmatchedIdentifiedMin = 0;

            foreach (var observation in IdentifiedExits(later).OrderByDescending(item => item.TargetSessionItemId.HasValue))
            {
                var barcode = observation.DetectedBarcode!;
                var available = remaining.Where(item => item.Barcode == barcode && item.PlacementSequence < later.Sequence).ToList();
                var unit = CartMovementProcessor.ChooseExit(observation, later, available, preferRemovalIntent: false);

                // Match distinct remaining units across observations in `later` so multi-observation later exits
                // cannot double-spend the same `laterPending` balance.
                var unmatchedPool = available.Where(item => !laterMatchedIds.Contains(item.Id)).ToList();
                var matchedForLater = CartMovementProcessor.ChooseExit(observation, later, unmatchedPool, preferRemovalIntent: false);
                if (matchedForLater is not null)
                    laterMatchedIds.Add(matchedForLater.Id);
                else
                {
                    if (observation.TargetSessionItemId.HasValue || !laterHasPending) return false;
                    unmatchedIdentifiedMin += CartWeightRange.For(observation.ExpectedWeightG, observation.WeightTolerancePercent).Min;
                }

                // نحتفظ أيضًا بالصنف اللاحق الذي لا يغطيه المعلق المتبقي، حتى لو لم يصبح رصيده صفرًا.
                if (!RequiresInvoiceUnit(observation, later, unit, laterPending, laterPendingUncertainty)) continue;
                requiredCounts[barcode] = requiredCounts.GetValueOrDefault(barcode) + 1;
                if (available.Count < requiredCounts[barcode]
                    || observation.TargetSessionItemId.HasValue && available.All(item => item.Id != observation.TargetSessionItemId))
                    return false;
            }

            if (unmatchedIdentifiedMin > laterPendingMax) return false;
        }
        return true;
    }

    public static (IReadOnlyList<CartExitChoiceResponse> Choices, bool Complete, bool PendingOnly) Find(
        IEnumerable<SessionItem> invoice, CartMovement report, IEnumerable<CartMovement> queue)
    {
        var all = invoice.ToList();
        var eligible = Eligible(all, report);
        var observations = OpenExitObservations(report);
        var identified = IdentifiedExits(report);
        var weight = report.UnconfirmedExitWeightG!.Value;
        var pending = report.ExitPendingWeightG;
        var pendingUncertainty = report.ExitPendingUncertaintyG;
        var hasPending = pending > 0 || pendingUncertainty > 0;
        var queueList = queue.ToList();
        var distinguishedIds = queueList.Where(item => IsOpen(item) && item.Sequence >= report.Sequence)
            .Append(report)
            .SelectMany(item => item.Items)
            .Where(item => item.TargetSessionItemId.HasValue)
            .Select(item => item.TargetSessionItemId!.Value)
            .ToHashSet();

        var required = new List<Guid>();
        var strictRequired = new List<Guid>();

        // Reserve invoice units greedily in purchase order without running non-monotonic Pending depletion
        // on partial selections (full Pending depletion lookahead runs once the complete selection is formed).
        foreach (var observation in identified.OrderByDescending(item => item.TargetSessionItemId.HasValue))
        {
            var candidates = eligible.Where(item => item.Barcode == observation.DetectedBarcode && !required.Contains(item.Id))
                .Where(item => SelectionLeavesLaterEvidence(all, report,
                    eligible.Where(unit => required.Contains(unit.Id)).Append(item).ToList(),
                    queueList, checkPendingDepletion: false)).ToList();
            // For untargeted observations, avoid locking a piece explicitly targeted by a later queued exit
            // whenever an untargeted sibling exists.
            var pool = !observation.TargetSessionItemId.HasValue
                && candidates.Any(item => !distinguishedIds.Contains(item.Id))
                ? candidates.Where(item => !distinguishedIds.Contains(item.Id)).ToList()
                : candidates;
            // أزرار الإزالة التي ضغطت لاحقًا لا تغير ترتيب أسعار خروج مسجل بالفعل.
            var unit = CartMovementProcessor.ChooseExit(observation, report, pool, preferRemovalIntent: false);
            if (!RequiresInvoiceUnit(observation, report, unit, pending, pendingUncertainty)) continue;
            if (unit is null) return ([], true, false);
            required.Add(unit.Id);
            if (observation.TargetSessionItemId.HasValue || candidates.Count == 1)
                strictRequired.Add(unit.Id);
        }
        var hasDistinctWeightSibling = required.Any(id => !strictRequired.Contains(id)
            && eligible.FirstOrDefault(item => item.Id == id) is { } locked
            && eligible.Any(other => other.Id != locked.Id
                && other.Barcode == locked.Barcode
                && (other.ExpectedWeightG != locked.ExpectedWeightG
                    || other.WeightTolerancePercent != locked.WeightTolerancePercent)));

        var known = eligible.Where(item => required.Contains(item.Id)).ToList();
        if (!hasDistinctWeightSibling && IsKnownInvoiceExit(known, report) && SelectionLeavesLaterEvidence(all, report, known, queueList))
            return ([new(required, (int)Math.Min(int.MaxValue, known.Sum(item => (long)item.ExpectedWeightG!.Value)), 0)], true, false);

        bool Allowed(IReadOnlyList<Guid> ids)
        {
            var selected = eligible.Where(item => ids.Contains(item.Id)).ToList();
            return SelectionMatchesIdentification(selected, report) && SelectionLeavesLaterEvidence(all, report, selected, queueList);
        }

        var initialRequired = hasDistinctWeightSibling ? strictRequired : required;
        var matches = CartExitChoiceBuilder.Find(eligible, weight, pending,
            report.ExitWeightUncertaintyG, pendingUncertainty, initialRequired, Allowed, distinguishedIds);
        // If greedy oldest-unit locking yielded no valid choice or locked a piece explicitly targeted later,
        // retry with only unambiguous required IDs.
        if (!hasDistinctWeightSibling && strictRequired.Count < required.Count
            && (matches.Choices.Count == 0 || required.Any(id => !strictRequired.Contains(id) && distinguishedIds.Contains(id))))
            matches = CartExitChoiceBuilder.Find(eligible, weight, pending,
                report.ExitWeightUncertaintyG, pendingUncertainty, strictRequired, Allowed, distinguishedIds);

        var choices = matches.Choices.Select(choice => choice with
        {
            PendingWeightG = PendingPart(eligible.Where(item => choice.SessionItemIds.Contains(item.Id)).ToList(), report)
        }).ToList();
        // Unbilled recognized observations only settle as Pending-only when their weight actually explains the exit drop
        // AND leaving Pending consumed does not contradict later queued exits.
        var identifiedRange = CartWeightPolicy.Sum(identified.Select(observation =>
            CartWeightRange.For(observation.ExpectedWeightG, observation.WeightTolerancePercent)));
        var knownUnbilled = identified.Count > 0 && identified.Count == observations.Count
            && identified.All(observation => !eligible.Any(item => item.Barcode == observation.DetectedBarcode))
            && identifiedRange.Expand(report.ExitWeightUncertaintyG).Contains(weight)
            && Allowed([]);
        var pendingOnly = hasPending && weight <= (long)pending + pendingUncertainty + report.ExitWeightUncertaintyG
            && (knownUnbilled || matches.Complete && choices.Count > 0 && choices.All(choice => choice.SessionItemIds.Count == 0));
        return (choices, matches.Complete, pendingOnly);
    }

    private static bool RequiresInvoiceUnit(CartMovementItem observation, CartMovement report, SessionItem? unit,
        int pending, int pendingUncertainty)
    {
        if (observation.TargetSessionItemId.HasValue || (pending == 0 && pendingUncertainty == 0)) return true;
        var observationRange = CartWeightRange.For(observation.ExpectedWeightG, observation.WeightTolerancePercent);
        var unitRange = unit is not null ? CartMovementProcessor.UnitRange(unit) : observationRange;
        var pendingMaximum = (long)pending + pendingUncertainty + report.ExitWeightUncertaintyG;
        return observationRange.Min > pendingMaximum
            || IdentifiedExits(report).Count == 1 && OpenExitObservations(report).Count == 1
                && report.UnconfirmedExitWeightG!.Value > pendingMaximum
                && unitRange.Expand(report.ExitWeightUncertaintyG).Contains(report.UnconfirmedExitWeightG.Value);
    }
}
