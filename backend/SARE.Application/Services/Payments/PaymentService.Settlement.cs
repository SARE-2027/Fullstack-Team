using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentValidation;
using SARE.Application.Common;
using SARE.Application.Common.Exceptions;
using SARE.Application.Common.Interfaces.Payments;
using SARE.Application.DTOs.Payments;
using SARE.Domain.Cart;
using SARE.Domain.Enums;
using SARE.Domain.Payments;
using SARE.Domain.Users;

namespace SARE.Application.Services.Payments;

public sealed partial class PaymentService
{
    public async Task<IReadOnlyList<CashierQueueItemResponse>> GetCashierPendingQueueAsync(CancellationToken ct = default)
    {
        var pending = await payments.GetPendingQueueAsync(ct);
        if (pending.Count == 0) return [];

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var toExpire = new List<PaymentTransaction>();
        var expiredToNotify = new List<PaymentTransaction>();
        var active = new List<PaymentTransaction>();

        foreach (var tx in pending)
        {
            if (tx.Status == PaymentStatus.Pending && tx.ExpiresAtUtc.HasValue && tx.ExpiresAtUtc.Value <= now)
            {
                tx.Status = PaymentStatus.Expired;
                tx.FailureCode = "PAYMENT_EXPIRED";
                tx.FailureReason = "Payment attempt expired before confirmation.";
                tx.UpdatedAtUtc = now;
                toExpire.Add(tx);
            }
            else if (tx.Status == PaymentStatus.Pending)
            {
                active.Add(tx);
            }
        }

        if (toExpire.Count > 0)
        {
            if (await payments.TryUpdateTransactionsAsync(toExpire, ct))
            {
                expiredToNotify.AddRange(toExpire);
            }
            else
            {
                foreach (var tx in toExpire)
                {
                    if (await payments.TryUpdateTransactionAsync(tx, ct))
                        expiredToNotify.Add(tx);
                    else if (tx.Status == PaymentStatus.Pending)
                        active.Add(tx);
                }
            }
        }

        var sessionIds = pending
            .Where(tx => tx.SessionId.HasValue)
            .Select(tx => tx.SessionId!.Value)
            .Distinct()
            .ToArray();
        var sessionMap = await sessions.GetByIdsAsync(sessionIds, ct);

        var userIds = pending
            .Select(tx => tx.SessionId.HasValue && sessionMap.TryGetValue(tx.SessionId.Value, out var session) && session.UserId.HasValue
                ? session.UserId
                : tx.UserId)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();
        var userMap = await users.GetByIdsAsync(userIds, ct);

        foreach (var tx in expiredToNotify)
        {
            var handler = registry.Find(tx.ProviderKey);
            if (handler?.Capabilities.SupportsManualConfirmation == true)
            {
                await paymentNotifications.NotifyCashierPaymentUpdatedAsync(
                    BuildCashierQueueItemFromMaps(tx, sessionMap, userMap), ct);
            }
        }

        return active
            .Select(tx => BuildCashierQueueItemFromMaps(tx, sessionMap, userMap))
            .ToList();
    }

    public async Task<CashierQueueItemResponse> GetCashierPaymentByReferenceAsync(string referenceCode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(referenceCode))
            throw new BusinessRuleException("Reference code is required.", "VALIDATION_FAILED");

        var tx = await payments.GetTransactionByReferenceCodeAsync(referenceCode.Trim().ToUpperInvariant(), ct)
            ?? throw new NotFoundException("PaymentTransaction", referenceCode);

        await ExpireIfNeededAsync(tx, ct);
        return await BuildCashierQueueItemAsync(tx, ct);
    }

    public async Task<PaymentTransactionResponse> ConfirmCashierPaymentAsync(
        Guid paymentId,
        Guid staffUserId,
        StaffPaymentDecisionRequest? request = null,
        CancellationToken ct = default)
    {
        if (staffUserId == Guid.Empty)
            throw new UnauthorizedException("An identifiable staff user is required.");

        var tx = await payments.GetTransactionByIdAsync(paymentId, ct)
            ?? throw new NotFoundException("PaymentTransaction", paymentId);

        if (tx.Status == PaymentStatus.Succeeded)
            return ToResponse(tx);

        await ExpireIfNeededAsync(tx, ct);
        if (tx.Status != PaymentStatus.Pending)
            throw new ConflictException($"Payment is in '{tx.Status}' state and cannot be confirmed.", "PAYMENT_NOT_PENDING");

        var method = await payments.GetPaymentMethodByCodeAsync(tx.PaymentMethodCode, ct)
            ?? throw new NotFoundException("PaymentMethod", tx.PaymentMethodCode);
        var handler = registry.GetRequired(tx.ProviderKey);
        if (!handler.Capabilities.SupportsManualConfirmation)
            throw new BusinessRuleException($"Payment provider '{tx.ProviderKey}' does not support manual confirmation.", "MANUAL_CONFIRM_NOT_SUPPORTED");

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var confirmResult = await handler.ConfirmAsync(
            new PaymentConfirmationContext(tx, method, staffUserId, PaymentVerificationSource.CashierManual, request?.Notes, now), ct);

        if (!confirmResult.Succeeded)
            throw new ConflictException(confirmResult.FailureReason ?? "Confirmation rejected by payment handler.", confirmResult.FailureCode ?? "CONFIRMATION_REJECTED");

        if (!string.IsNullOrWhiteSpace(confirmResult.ProviderTransactionId))
            tx.ProviderTransactionId = confirmResult.ProviderTransactionId;

        await SettleAsync(
            tx,
            PaymentVerificationSource.CashierManual,
            staffUserId,
            request?.Notes,
            allowLateOrReviewFallback: false,
            ct);

        return ToResponse(tx);
    }

    public async Task<PaymentTransactionResponse> RejectCashierPaymentAsync(
        Guid paymentId,
        Guid staffUserId,
        StaffPaymentDecisionRequest? request = null,
        CancellationToken ct = default)
    {
        if (staffUserId == Guid.Empty)
            throw new UnauthorizedException("An identifiable staff user is required.");

        var tx = await payments.GetTransactionByIdAsync(paymentId, ct)
            ?? throw new NotFoundException("PaymentTransaction", paymentId);

        await ExpireIfNeededAsync(tx, ct);
        if (tx.Status is PaymentStatus.Cancelled or PaymentStatus.Failed or PaymentStatus.Expired)
            return ToResponse(tx);

        if (tx.Status != PaymentStatus.Pending)
            throw new ConflictException($"Payment is in '{tx.Status}' state and cannot be rejected.", "PAYMENT_NOT_PENDING");

        var now = timeProvider.GetUtcNow().UtcDateTime;
        tx.Status = PaymentStatus.Failed;
        tx.ConfirmedByUserId = staffUserId;
        tx.FailureCode = "REJECTED_BY_STAFF";
        tx.FailureReason = string.IsNullOrWhiteSpace(request?.Notes) ? "Payment was rejected by staff." : request.Notes.Trim();
        tx.UpdatedAtUtc = now;

        await uow.ExecuteTransactionAsync(async () =>
        {
            await payments.UpdateTransactionAsync(tx, ct);
            if (tx.SessionId.HasValue)
            {
                var session = await sessions.GetByIdAsync(tx.SessionId.Value, ct);
                if (session is not null && session.Status == SessionStatus.Open)
                    await sessions.UpdateAsync(session, ct);
            }
        }, ct);

        if (tx.SessionId.HasValue)
        {
            var summary = await sessionService.GetSessionSummaryAsync(tx.SessionId.Value, ct);
            await cartNotifications.NotifySessionUpdatedAsync(summary, ct);
        }

        await NotifyCashierQueueAsync(tx, ct);
        return ToResponse(tx);
    }

    public async Task<TransferInboxResult> ProcessTransferInboxAsync(
        TransferInboxRequest request,
        string? providedSecret,
        CancellationToken ct = default)
    {
        VerifyTransferInboxSecret(providedSecret);
        await transferInboxValidator.ValidateAndThrowAsync(request, ct);

        var providerKey = request.ProviderKey.Trim().ToLowerInvariant();
        if (!registry.IsRegistered(providerKey))
            throw new NotFoundException("PaymentProvider", providerKey);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var receivedAt = request.ReceivedAtUtc?.ToUniversalTime() ?? now;
        var externalEventId = string.IsNullOrWhiteSpace(request.ExternalEventId)
            ? ComputeStableHash($"{providerKey}|{request.RawMessage.Trim()}|{receivedAt:O}")
            : request.ExternalEventId.Trim();

        var existingEvent = await payments.GetWebhookEventAsync(providerKey, externalEventId, ct);
        if (existingEvent is not null)
        {
            return new TransferInboxResult(
                Outcome: $"duplicate:{existingEvent.ProcessingOutcome}",
                MatchedPaymentId: existingEvent.PaymentTransactionId,
                ParsedAmountMinor: null,
                ParsedSender: null,
                ParsedReferenceCode: null,
                Detail: "Transfer notification was already processed.");
        }

        var parsed = transferParser.Parse(providerKey, request.RawMessage);
        if (!parsed.Parsed || !parsed.AmountMinor.HasValue || parsed.AmountMinor.Value <= 0)
        {
            await RecordWebhookEventAsync(providerKey, externalEventId, null, "transfer_inbox", true, "unparsed", request.RawMessage, receivedAt, now, ct);
            return new TransferInboxResult("unparsed", null, null, parsed.SenderIdentifier, parsed.ReferenceCode, parsed.FailureReason ?? "Could not extract transfer amount.");
        }

        var amountMinor = parsed.AmountMinor.Value;
        PaymentTransaction? matched = null;
        var candidateIds = new List<Guid>();
        string outcomeCode;
        string detail;

        // 1. Exact reference code match (even if recently expired/cancelled, so real money is never lost).
        if (!string.IsNullOrWhiteSpace(parsed.ReferenceCode))
        {
            var byRef = await payments.GetTransactionByReferenceCodeAsync(parsed.ReferenceCode.ToUpperInvariant(), ct);
            if (byRef is not null
                && string.Equals(byRef.ProviderKey, providerKey, StringComparison.OrdinalIgnoreCase)
                && byRef.AmountMinor == amountMinor
                && byRef.Status is PaymentStatus.Pending or PaymentStatus.Expired or PaymentStatus.Cancelled)
            {
                matched = byRef;
            }
        }

        // 2. Active pending transactions for the same provider & exact amount.
        if (matched is null)
        {
            var pendingSameAmount = await payments.GetPendingByProviderAndAmountAsync(providerKey, amountMinor, ct);
            var activeCandidates = new List<PaymentTransaction>();
            foreach (var candidate in pendingSameAmount)
            {
                await ExpireIfNeededAsync(candidate, ct);
                if (candidate.Status == PaymentStatus.Pending)
                    activeCandidates.Add(candidate);
            }

            candidateIds = activeCandidates.Select(c => c.Id).ToList();

            if (activeCandidates.Count > 0 && !string.IsNullOrWhiteSpace(parsed.SenderIdentifier))
            {
                var normalizedSender = NormalizeSenderIdentifier(parsed.SenderIdentifier);
                var senderMatches = activeCandidates
                    .Where(c => !string.IsNullOrWhiteSpace(c.SenderIdentifier)
                        && NormalizeSenderIdentifier(c.SenderIdentifier) == normalizedSender)
                    .ToList();

                if (senderMatches.Count == 1)
                {
                    matched = senderMatches[0];
                }
            }

            if (matched is null && activeCandidates.Count == 1)
            {
                var method = await payments.GetPaymentMethodByCodeAsync(activeCandidates[0].PaymentMethodCode, ct);
                var requireSender = ReadBoolSetting(method?.SettingsJson, "requireSenderMatch", defaultValue: false);
                if (!requireSender)
                {
                    matched = activeCandidates[0];
                }
            }
        }

        if (matched is not null)
        {
            await SettleAsync(
                matched,
                PaymentVerificationSource.TransferAutoMatch,
                staffUserId: null,
                notes: $"Auto-matched from {providerKey} transfer notification.",
                allowLateOrReviewFallback: true,
                ct);

            outcomeCode = matched.Status == PaymentStatus.Succeeded ? "matched_settled" : "matched_needs_review";
            detail = matched.Status == PaymentStatus.Succeeded
                ? $"Payment {matched.Id} automatically confirmed."
                : $"Payment {matched.Id} matched but requires staff review ({matched.FailureCode}).";

            await RecordWebhookEventAsync(providerKey, externalEventId, matched.Id, "transfer_inbox", true, outcomeCode, request.RawMessage, receivedAt, now, ct);
            return new TransferInboxResult(outcomeCode, matched.Id, amountMinor, parsed.SenderIdentifier, parsed.ReferenceCode, detail);
        }

        outcomeCode = candidateIds.Count > 1 ? "ambiguous_match" : "no_match";
        detail = candidateIds.Count > 1
            ? $"Multiple ({candidateIds.Count}) pending {providerKey} payments match {amountMinor} minor units; forwarded to cashier queue."
            : $"No uniquely matching pending {providerKey} payment found for {amountMinor} minor units; forwarded to cashier queue.";

        await RecordWebhookEventAsync(providerKey, externalEventId, null, "transfer_inbox", true, outcomeCode, request.RawMessage, receivedAt, now, ct);
        await paymentNotifications.NotifyTransferInboxAlertAsync(
            new TransferInboxAlertDto(providerKey, outcomeCode, amountMinor, parsed.SenderIdentifier, parsed.ReferenceCode, candidateIds, receivedAt), ct);

        return new TransferInboxResult(outcomeCode, null, amountMinor, parsed.SenderIdentifier, parsed.ReferenceCode, detail);
    }

    public async Task<ProviderWebhookResult> ProcessProviderWebhookAsync(
        string providerKey,
        string rawBody,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken ct = default)
    {
        var normalizedProvider = providerKey.Trim().ToLowerInvariant();
        var handler = registry.Find(normalizedProvider)
            ?? throw new NotFoundException("PaymentProvider", normalizedProvider);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var parsed = await handler.ParseWebhookAsync(
            new PaymentWebhookContext(normalizedProvider, rawBody, headers, now), ct);

        if (!parsed.SignatureValid)
        {
            if (!string.IsNullOrWhiteSpace(parsed.ExternalEventId))
            {
                var dup = await payments.GetWebhookEventAsync(normalizedProvider, parsed.ExternalEventId, ct);
                if (dup is null)
                {
                    await RecordWebhookEventAsync(normalizedProvider, parsed.ExternalEventId, parsed.TransactionId, parsed.EventType, false, "invalid_signature", rawBody, now, now, ct);
                }
            }

            throw new UnauthorizedException(parsed.FailureReason ?? "Invalid webhook signature.", parsed.FailureCode ?? "INVALID_WEBHOOK_SIGNATURE");
        }

        var eventId = string.IsNullOrWhiteSpace(parsed.ExternalEventId)
            ? ComputeStableHash($"{normalizedProvider}|{rawBody}")
            : parsed.ExternalEventId;

        var existingEvent = await payments.GetWebhookEventAsync(normalizedProvider, eventId, ct);
        if (existingEvent is not null)
            return new ProviderWebhookResult($"duplicate:{existingEvent.ProcessingOutcome}", existingEvent.PaymentTransactionId, "Webhook event already processed.");

        PaymentTransaction? tx = null;
        if (parsed.TransactionId.HasValue)
            tx = await payments.GetTransactionByIdAsync(parsed.TransactionId.Value, ct);
        if (tx is null && !string.IsNullOrWhiteSpace(parsed.ProviderTransactionId))
            tx = await payments.GetTransactionByProviderIdAsync(normalizedProvider, parsed.ProviderTransactionId, ct);
        if (tx is null && !string.IsNullOrWhiteSpace(parsed.ReferenceCode))
            tx = await payments.GetTransactionByReferenceCodeAsync(parsed.ReferenceCode.ToUpperInvariant(), ct);

        if (tx is null)
        {
            await RecordWebhookEventAsync(normalizedProvider, eventId, null, parsed.EventType, true, "transaction_not_found", rawBody, now, now, ct);
            return new ProviderWebhookResult("transaction_not_found", null, "No matching payment transaction found.");
        }

        string outcome;
        if (parsed.TargetStatus == PaymentStatus.Succeeded)
        {
            await SettleAsync(tx, PaymentVerificationSource.Webhook, null, $"Settled by {normalizedProvider} webhook.", allowLateOrReviewFallback: true, ct);
            outcome = tx.Status == PaymentStatus.Succeeded ? "settled" : "needs_review";
        }
        else if (parsed.TargetStatus is PaymentStatus.Failed or PaymentStatus.Expired or PaymentStatus.Cancelled && tx.Status == PaymentStatus.Pending)
        {
            tx.Status = parsed.TargetStatus.Value;
            tx.FailureCode = parsed.FailureCode ?? $"WEBHOOK_{parsed.TargetStatus.Value.ToString().ToUpperInvariant()}";
            tx.FailureReason = parsed.FailureReason;
            tx.UpdatedAtUtc = now;
            await payments.UpdateTransactionAsync(tx, ct);
            if (tx.SessionId.HasValue)
            {
                var summary = await sessionService.GetSessionSummaryAsync(tx.SessionId.Value, ct);
                await cartNotifications.NotifySessionUpdatedAsync(summary, ct);
            }
            outcome = $"updated_{tx.Status.ToString().ToLowerInvariant()}";
        }
        else
        {
            outcome = "ignored";
        }

        await RecordWebhookEventAsync(normalizedProvider, eventId, tx.Id, parsed.EventType, true, outcome, rawBody, now, now, ct);
        return new ProviderWebhookResult(outcome, tx.Id, null);
    }

    public async Task<PaymentTransactionResponse> SimulateMockOutcomeAsync(
        Guid paymentId,
        bool succeed,
        string? reason = null,
        CancellationToken ct = default)
    {
        if (!options.Value.EnableMockProvider)
            throw new ForbiddenException("Mock payment simulation is disabled in this environment.");

        var tx = await payments.GetTransactionByIdAsync(paymentId, ct)
            ?? throw new NotFoundException("PaymentTransaction", paymentId);

        if (!string.Equals(tx.ProviderKey, "mock", StringComparison.OrdinalIgnoreCase))
            throw new BusinessRuleException("Simulation endpoints only operate on mock payments.", "NOT_A_MOCK_PAYMENT");

        if (succeed)
        {
            await SettleAsync(tx, PaymentVerificationSource.MockSimulation, null, reason ?? "Simulated mock payment completion.", allowLateOrReviewFallback: true, ct);
            return ToResponse(tx);
        }

        await ExpireIfNeededAsync(tx, ct);
        if (tx.Status != PaymentStatus.Pending)
            return ToResponse(tx);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        tx.Status = PaymentStatus.Failed;
        tx.VerificationSource = PaymentVerificationSource.MockSimulation;
        tx.FailureCode = "MOCK_FAILED";
        tx.FailureReason = string.IsNullOrWhiteSpace(reason) ? "Simulated payment failure." : reason.Trim();
        tx.UpdatedAtUtc = now;

        await uow.ExecuteTransactionAsync(async () =>
        {
            await payments.UpdateTransactionAsync(tx, ct);
            if (tx.SessionId.HasValue)
            {
                var session = await sessions.GetByIdAsync(tx.SessionId.Value, ct);
                if (session is not null && session.Status == SessionStatus.Open)
                    await sessions.UpdateAsync(session, ct);
            }
        }, ct);

        if (tx.SessionId.HasValue)
        {
            var summary = await sessionService.GetSessionSummaryAsync(tx.SessionId.Value, ct);
            await cartNotifications.NotifySessionUpdatedAsync(summary, ct);
        }

        return ToResponse(tx);
    }

    public async Task<IReadOnlyList<PaymentTransactionResponse>> GetNeedsReviewPaymentsAsync(CancellationToken ct = default)
    {
        var list = await payments.GetNeedsReviewTransactionsAsync(ct);
        return list.Select(ToResponse).ToList();
    }

    public async Task<PaymentTransactionResponse> ResolveReviewPaymentAsync(
        Guid paymentId,
        Guid adminUserId,
        ResolveReviewPaymentRequest request,
        CancellationToken ct = default)
    {
        if (adminUserId == Guid.Empty)
            throw new UnauthorizedException("An identifiable admin user is required.");

        await resolveReviewValidator.ValidateAndThrowAsync(request, ct);

        var tx = await payments.GetTransactionByIdAsync(paymentId, ct)
            ?? throw new NotFoundException("PaymentTransaction", paymentId);

        if (tx.Status != PaymentStatus.NeedsReview)
            throw new ConflictException($"Payment is in '{tx.Status}' state and does not require review.", "PAYMENT_NOT_IN_REVIEW");

        var now = timeProvider.GetUtcNow().UtcDateTime;
        tx.ReviewNotes = request.Notes.Trim();
        tx.ReviewedByUserId = adminUserId;
        tx.ReviewedAtUtc = now;
        tx.UpdatedAtUtc = now;

        await payments.UpdateTransactionAsync(tx, ct);
        return ToResponse(tx);
    }

    private async Task CompleteInstantWalletSessionPaymentAsync(
        Session session,
        PaymentTransaction tx,
        Guid payerUserId,
        DateTime now,
        CancellationToken ct)
    {
        await uow.ExecuteTransactionAsync(async () =>
        {
            var wallet = await wallets.GetByUserIdAsync(payerUserId, ct);
            if (wallet is null || wallet.BalanceMinor < tx.AmountMinor)
                throw new ConflictException("Insufficient wallet balance for this session.", "INSUFFICIENT_WALLET_BALANCE");

            var before = wallet.BalanceMinor;
            var after = before - tx.AmountMinor;
            wallet.BalanceMinor = after;
            wallet.UpdatedAtUtc = now;
            await wallets.UpdateWalletAsync(wallet, ct);

            tx.Status = PaymentStatus.Succeeded;
            tx.VerificationSource = PaymentVerificationSource.Instant;
            tx.ReceiptNumber ??= GenerateReceiptNumber(now);
            tx.CompletedAtUtc = now;
            tx.UpdatedAtUtc = now;
            await payments.AddTransactionAsync(tx, ct);

            var ledger = new WalletLedgerEntry
            {
                Id = Guid.NewGuid(),
                UserId = payerUserId,
                EntryType = WalletLedgerEntryType.SessionPayment,
                AmountDeltaMinor = -tx.AmountMinor,
                BalanceBeforeMinor = before,
                BalanceAfterMinor = after,
                PaymentTransactionId = tx.Id,
                SessionId = session.Id,
                IdempotencyKey = $"pay:{tx.Id:N}",
                Notes = $"Paid session {session.Id}",
                CreatedAtUtc = now
            };
            await wallets.AddLedgerEntryAsync(ledger, ct);

            await ClosePaidSessionInsideTransactionAsync(session, tx.AmountMinor, closedByUserId: null, now, ct);
        }, ct);
    }

    private async Task CompleteInstantSessionPaymentAsync(Session session, PaymentTransaction tx, DateTime now, CancellationToken ct)
    {
        await uow.ExecuteTransactionAsync(async () =>
        {
            tx.ReceiptNumber ??= GenerateReceiptNumber(now);
            tx.CompletedAtUtc = now;
            tx.UpdatedAtUtc = now;
            await payments.AddTransactionAsync(tx, ct);
            await ClosePaidSessionInsideTransactionAsync(session, tx.AmountMinor, closedByUserId: null, now, ct);
        }, ct);
    }

    private async Task SettleAsync(
        PaymentTransaction tx,
        PaymentVerificationSource verificationSource,
        Guid? staffUserId,
        string? notes,
        bool allowLateOrReviewFallback,
        CancellationToken ct)
    {
        if (tx.Status == PaymentStatus.Succeeded) return;

        var now = timeProvider.GetUtcNow().UtcDateTime;

        if (tx.Purpose == PaymentPurpose.WalletTopUp)
        {
            await uow.ExecuteTransactionAsync(async () =>
            {
                tx.Status = PaymentStatus.Succeeded;
                tx.VerificationSource = verificationSource;
                tx.ConfirmedByUserId = staffUserId;
                tx.ReceiptNumber ??= GenerateReceiptNumber(now);
                tx.FailureCode = null;
                tx.FailureReason = null;
                tx.CompletedAtUtc = now;
                tx.UpdatedAtUtc = now;
                await payments.UpdateTransactionAsync(tx, ct);
                await CreditWalletInsideTransactionAsync(tx, staffUserId, now, ct);
            }, ct);

            var handler = registry.Find(tx.ProviderKey);
            if (handler?.Capabilities.SupportsManualConfirmation == true)
                await NotifyCashierQueueAsync(tx, ct);
            return;
        }

        var session = tx.SessionId.HasValue ? await sessions.GetByIdAsync(tx.SessionId.Value, ct) : null;
        if (session is null)
            throw new NotFoundException("Session", tx.SessionId ?? Guid.Empty);

        var readinessError = await CheckSessionCheckoutReadinessAsync(session, tx.AmountMinor, ct);

        if (readinessError is null)
        {
            await uow.ExecuteTransactionAsync(async () =>
            {
                tx.Status = PaymentStatus.Succeeded;
                tx.VerificationSource = verificationSource;
                tx.ConfirmedByUserId = staffUserId;
                tx.ReceiptNumber ??= GenerateReceiptNumber(now);
                tx.FailureCode = null;
                tx.FailureReason = null;
                tx.CompletedAtUtc = now;
                tx.UpdatedAtUtc = now;
                await payments.UpdateTransactionAsync(tx, ct);

                await ClosePaidSessionInsideTransactionAsync(session, tx.AmountMinor, staffUserId, now, ct);
            }, ct);

            var summary = await sessionService.GetSessionSummaryAsync(session.Id, ct);
            await cartNotifications.NotifySessionUpdatedAsync(summary, ct);
            await PublishCartUpdatedAsync(summary.CartId, now, ct);
            await cartNotifications.NotifyCheckoutSuccessAsync(summary.CartId, summary.SessionId, tx.AmountMinor, tx.ReceiptNumber!);
        }
        else if (!allowLateOrReviewFallback)
        {
            throw new ConflictException(readinessError.Value.Message, readinessError.Value.Code);
        }
        else
        {
            await uow.ExecuteTransactionAsync(async () =>
            {
                tx.Status = PaymentStatus.NeedsReview;
                tx.VerificationSource = verificationSource;
                tx.ConfirmedByUserId = staffUserId;
                tx.FailureCode = $"LATE_PAYMENT_{readinessError.Value.Code}";
                tx.FailureReason = string.IsNullOrWhiteSpace(notes)
                    ? readinessError.Value.Message
                    : $"{readinessError.Value.Message} ({notes.Trim()})";
                tx.CompletedAtUtc = now;
                tx.UpdatedAtUtc = now;
                await payments.UpdateTransactionAsync(tx, ct);

                if (session.Status == SessionStatus.Open && session.BasketState != BasketState.Auditing)
                {
                    session.BasketState = BasketState.NeedsStaff;
                    session.StaffRequestedAt ??= now;
                    session.StaffRequestReason = "PAYMENT_NEEDS_REVIEW";
                    await sessions.UpdateAsync(session, ct);
                }
            }, ct);

            var summary = await sessionService.GetSessionSummaryAsync(session.Id, ct);
            await cartNotifications.NotifySessionUpdatedAsync(summary, ct);
        }

        var txHandler = registry.Find(tx.ProviderKey);
        if (txHandler?.Capabilities.SupportsManualConfirmation == true)
            await NotifyCashierQueueAsync(tx, ct);
    }

    private async Task CreditWalletInsideTransactionAsync(
        PaymentTransaction tx,
        Guid? performedByUserId,
        DateTime now,
        CancellationToken ct)
    {
        var userId = tx.UserId ?? throw new InvalidOperationException("Wallet top-up transaction is missing UserId.");
        var ledgerKey = $"topup:{tx.Id:N}";
        if (await wallets.GetLedgerEntryByIdempotencyKeyAsync(ledgerKey, ct) is not null)
            return;

        var wallet = await wallets.GetByUserIdAsync(userId, ct);
        var isNew = wallet is null;
        wallet ??= new UserWallet
        {
            UserId = userId,
            BalanceMinor = 0,
            Currency = tx.Currency,
            UpdatedAtUtc = now
        };

        var before = wallet.BalanceMinor;
        var after = checked(before + tx.AmountMinor);
        wallet.BalanceMinor = after;
        wallet.UpdatedAtUtc = now;

        if (isNew)
            await wallets.AddWalletAsync(wallet, ct);
        else
            await wallets.UpdateWalletAsync(wallet, ct);

        var entryType = string.Equals(tx.ProviderKey, "cashier", StringComparison.OrdinalIgnoreCase)
            ? WalletLedgerEntryType.TopUpCash
            : WalletLedgerEntryType.TopUpTransfer;

        await wallets.AddLedgerEntryAsync(new WalletLedgerEntry
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            EntryType = entryType,
            AmountDeltaMinor = tx.AmountMinor,
            BalanceBeforeMinor = before,
            BalanceAfterMinor = after,
            PaymentTransactionId = tx.Id,
            PerformedByUserId = performedByUserId,
            IdempotencyKey = ledgerKey,
            Notes = $"Wallet top-up via {tx.PaymentMethodCode}",
            CreatedAtUtc = now
        }, ct);
    }

    private async Task ClosePaidSessionInsideTransactionAsync(
        Session session,
        int paidAmountMinor,
        Guid? closedByUserId,
        DateTime now,
        CancellationToken ct)
    {
        session.Status = SessionStatus.Closed;
        session.ClosedAt = now;
        session.LastActivityAt = now;
        session.ClosedBy = closedByUserId;
        session.CloseReason = CloseReason.Paid;
        session.TotalMinor = paidAmountMinor;
        await sessions.UpdateAsync(session, ct);

        var cart = await carts.GetByIdAsync(session.CartId, ct);
        if (cart is not null && cart.BatteryPct.HasValue && cart.BatteryPct.Value <= CartFleetRules.LowBatteryThresholdPct)
        {
            cart.Status = CartStatus.Disabled;
            await carts.UpdateAsync(cart, ct);
        }
    }

    private async Task PublishCartUpdatedAsync(string cartId, DateTime now, CancellationToken ct)
    {
        var snapshot = await carts.GetFleetSnapshotByIdAsync(cartId, ct);
        if (snapshot is not null)
            await cartNotifications.NotifyCartUpdatedAsync(CartFleetRules.ToResponse(snapshot, now), ct);
    }

    private async Task<int> EnsureSessionReadyForCheckoutAsync(Session session, int? expectedAmountMinor, CancellationToken ct)
    {
        var error = await CheckSessionCheckoutReadinessAsync(session, expectedAmountMinor, ct);
        if (error is not null)
            throw new ConflictException(error.Value.Message, error.Value.Code);

        return await sessions.GetActiveItemsTotalAsync(session.Id, ct);
    }

    private async Task<(string Code, string Message)?> CheckSessionCheckoutReadinessAsync(
        Session session,
        int? expectedAmountMinor,
        CancellationToken ct)
    {
        if (session.Status != SessionStatus.Open)
            return ("SESSION_CLOSED", $"Session {session.Id} is already '{session.Status}'.");

        if (await payments.HasSucceededPaymentForSessionAsync(session.Id, ct))
            return ("SESSION_ALREADY_PAID", "Session already has a succeeded payment.");

        if (await sessions.HasPendingChangesAsync(session.Id, ct))
            return ("PENDING_CHANGES", "Resolve pending movements, staff review, and removal requests before payment.");

        if (session.LastMovementSequence > 0 && session.BasketWeightG.HasValue)
        {
            var snapshot = await sessionService.GetSessionSummaryAsync(session.Id, ct);
            var range = CartWeightPolicy.Sum(snapshot.Items
                .Where(item => item.BasketPresence == BasketPresence.Inside)
                .Select(item => CartWeightRange.For(item.ExpectedWeightG, item.WeightTolerancePercent)));
            if (!snapshot.ExpectedBasketWeightG.HasValue || !range.Contains(session.BasketWeightG.Value))
                return ("BASKET_WEIGHT_MISMATCH", "Basket weight is not reconciled.");
        }

        var currentTotal = await sessions.GetActiveItemsTotalAsync(session.Id, ct);
        if (currentTotal <= 0)
            return ("EMPTY_CART", "Session has no billable items. Use CloseSession for an empty session.");

        if (expectedAmountMinor.HasValue && currentTotal != expectedAmountMinor.Value)
            return ("AMOUNT_MISMATCH", $"Session total ({currentTotal}) no longer matches payment amount ({expectedAmountMinor.Value}).");

        return null;
    }

    private async Task ExpireIfNeededAsync(PaymentTransaction tx, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (tx.Status != PaymentStatus.Pending || !tx.ExpiresAtUtc.HasValue || tx.ExpiresAtUtc.Value > now)
            return;

        tx.Status = PaymentStatus.Expired;
        tx.FailureCode = "PAYMENT_EXPIRED";
        tx.FailureReason = "Payment attempt expired before confirmation.";
        tx.UpdatedAtUtc = now;
        if (!await payments.TryUpdateTransactionAsync(tx, ct))
            return;

        var handler = registry.Find(tx.ProviderKey);
        if (handler?.Capabilities.SupportsManualConfirmation == true)
            await NotifyCashierQueueAsync(tx, ct);
    }

    private static CashierQueueItemResponse BuildCashierQueueItemFromMaps(
        PaymentTransaction tx,
        IReadOnlyDictionary<Guid, Session> sessionMap,
        IReadOnlyDictionary<Guid, User> userMap)
    {
        string? cartId = null;
        string? userName = null;
        if (tx.SessionId.HasValue && sessionMap.TryGetValue(tx.SessionId.Value, out var session))
        {
            cartId = session.CartId;
            if (session.UserId.HasValue && userMap.TryGetValue(session.UserId.Value, out var sessionUser))
                userName = sessionUser.Name;
        }
        else if (tx.UserId.HasValue && userMap.TryGetValue(tx.UserId.Value, out var user))
        {
            userName = user.Name;
        }

        return new CashierQueueItemResponse(
            tx.Id,
            tx.Purpose,
            tx.SessionId,
            cartId,
            tx.UserId,
            userName,
            tx.PaymentMethodCode,
            tx.ProviderKey,
            tx.AmountMinor,
            tx.Currency,
            tx.Status,
            tx.ReferenceCode,
            tx.CustomerSubmittedAtUtc,
            tx.SenderIdentifier,
            tx.SenderReference,
            tx.ExpiresAtUtc,
            tx.CreatedAtUtc);
    }

    private async Task<CashierQueueItemResponse> BuildCashierQueueItemAsync(PaymentTransaction tx, CancellationToken ct)
    {
        string? cartId = null;
        string? userName = null;
        if (tx.SessionId.HasValue)
        {
            var session = await sessions.GetByIdAsync(tx.SessionId.Value, ct);
            cartId = session?.CartId;
            if (session?.UserId is { } sessionUserId)
                userName = (await users.GetByIdAsync(sessionUserId, ct))?.Name;
        }
        else if (tx.UserId.HasValue)
        {
            userName = (await users.GetByIdAsync(tx.UserId.Value, ct))?.Name;
        }

        return new CashierQueueItemResponse(
            tx.Id,
            tx.Purpose,
            tx.SessionId,
            cartId,
            tx.UserId,
            userName,
            tx.PaymentMethodCode,
            tx.ProviderKey,
            tx.AmountMinor,
            tx.Currency,
            tx.Status,
            tx.ReferenceCode,
            tx.CustomerSubmittedAtUtc,
            tx.SenderIdentifier,
            tx.SenderReference,
            tx.ExpiresAtUtc,
            tx.CreatedAtUtc);
    }

    private async Task NotifyCashierQueueAsync(PaymentTransaction tx, CancellationToken ct)
    {
        var item = await BuildCashierQueueItemAsync(tx, ct);
        await paymentNotifications.NotifyCashierPaymentUpdatedAsync(item, ct);
    }

    private async Task RecordWebhookEventAsync(
        string providerKey,
        string externalEventId,
        Guid? paymentId,
        string eventType,
        bool signatureValid,
        string outcome,
        string payload,
        DateTime receivedAtUtc,
        DateTime processedAtUtc,
        CancellationToken ct)
    {
        await payments.AddWebhookEventAsync(new PaymentWebhookEvent
        {
            Id = Guid.NewGuid(),
            ProviderKey = providerKey,
            ExternalEventId = externalEventId,
            PaymentTransactionId = paymentId,
            EventType = eventType,
            SignatureValid = signatureValid,
            ProcessingOutcome = outcome,
            PayloadJson = payload.Length > 8000 ? payload[..8000] : payload,
            ReceivedAtUtc = receivedAtUtc,
            ProcessedAtUtc = processedAtUtc
        }, ct);
    }

    private void VerifyTransferInboxSecret(string? providedSecret)
    {
        var configured = options.Value.TransferInboxSecret;
        if (string.IsNullOrWhiteSpace(configured) || string.IsNullOrWhiteSpace(providedSecret))
            throw new UnauthorizedException("Invalid or missing transfer inbox secret.", "INVALID_TRANSFER_SECRET");

        var expectedBytes = Encoding.UTF8.GetBytes(configured);
        var providedBytes = Encoding.UTF8.GetBytes(providedSecret.Trim());
        if (expectedBytes.Length != providedBytes.Length
            || !CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes))
        {
            throw new UnauthorizedException("Invalid or missing transfer inbox secret.", "INVALID_TRANSFER_SECRET");
        }
    }

    private static string NormalizeSenderIdentifier(string value)
    {
        var trimmed = value.Trim().ToLowerInvariant();
        var digitsOnly = new string(trimmed.Where(char.IsDigit).ToArray());
        if (digitsOnly.StartsWith("201") && digitsOnly.Length == 12)
            return "0" + digitsOnly[2..];
        if (digitsOnly.Length == 11 && digitsOnly.StartsWith("01"))
            return digitsOnly;
        return trimmed;
    }

    private static bool ReadBoolSetting(string? settingsJson, string propertyName, bool defaultValue)
    {
        if (string.IsNullOrWhiteSpace(settingsJson)) return defaultValue;
        try
        {
            using var doc = JsonDocument.Parse(settingsJson);
            if (doc.RootElement.TryGetProperty(propertyName, out var prop)
                && prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return prop.GetBoolean();
            }
        }
        catch (JsonException)
        {
        }

        return defaultValue;
    }

    private static string ComputeStableHash(string input) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
}
