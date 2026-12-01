# Extensible Payments & In-App Wallet Guide

SARE's payment engine uses a **Plugin / Strategy + Hybrid DB Registry** architecture so the store works out of the box without paid merchant gateways (**Cash / POS Cashier + In-App Wallet + Vodafone Cash + InstaPay + Dev Mock**), while allowing external payment gateways (**Paymob / Stripe / Fawry / Apple Pay**) to be plugged in with 3 steps and zero changes to `PaymentService`, `SessionService`, `CartHub`, or controllers.

---

## 1. Built-In Payment Methods

Seeded automatically into `payment_methods` by `DbInitializer.SeedDefaultPaymentMethodsAsync`. An `Admin` can enable, disable, rename, reorder, or update merchant phone numbers / InstaPay IPA addresses **live without restarting the API**:

| Code | ProviderKey | Audience / Channel | Flow |
| --- | --- | --- | --- |
| `wallet` | `wallet` | Authenticated customers (in-app wallet) | One-tap instant debit with double-entry ledger row in `wallet_ledger_entries` and immediate session closure. |
| `instapay` | `instapay` | Kiosk, Mobile, Wallet Top-Up | Displays QR + IPA (`ipa` / `paymentLink` from `settings_json`) + reference code `SARE-XXXXXX`. Confirmed automatically via `transfer-inbox` or manually by a cashier. |
| `vodafone_cash` | `vodafone_cash` | Kiosk, Mobile, Wallet Top-Up | Displays USSD QR (`tel:*9*7*{merchant}*{amount}#` for integer amounts) + reference code. Confirmed automatically via `transfer-inbox` or manually by a cashier. |
| `cash` | `cashier` | Kiosk, Mobile, Wallet Top-Up | Generates short code `SARE-XXXXXX` + QR and appears in real time in the cashier queue via SignalR until staff confirms. |
| `pos` | `cashier` | Kiosk, Mobile, Wallet Top-Up | Same cashier flow, tagged as card terminal (POS). |
| `mock_instant` | `mock` | Dev / Demo only | Succeeds immediately (hidden automatically when `Payments:EnableMockProvider = false`). |
| `mock_qr` | `mock` | Dev / Demo only | Creates a pending transaction settled via `/api/v1/payments/mock/{id}/complete` or `/fail`. |

---

## 2. Smart Cart Payment Guards

1. **Preconditions for `InitiatePayment`:**
   - Session is `open` and `BasketState == Verified`.
   - `PendingWeightG == 0`, no pending movements, and no active removal requests (`RemovalRequestedAt == null`).
   - Measured basket weight matches the tolerance range of all `Inside` invoice items.
   - `TotalMinor > 0` (empty sessions close via `CloseSession` without payment).
   - No active `pending` payment (cancel it first) and no prior `succeeded` payment.
2. **PostgreSQL Double-Payment Protection:**
   - `ux_payment_transactions_pending_session`: at most one pending transaction per session.
   - `ux_payment_transactions_succeeded_session`: at most one succeeded transaction per session.
   - `ux_payment_transactions_idempotency_key`: deduplicates retries sharing the same `idempotencyKey`.
3. **Automatic Cancellation on Basket Changes:**
   - If a cart movement (`ReportCartMovement`), removal request (`RemoveSessionItem`), or staff help request (`RequestStaff`) arrives while a payment is `pending`, the pending payment is automatically cancelled (`BASKET_MODIFIED` / `REMOVAL_REQUESTED` / `STAFF_REVIEW_REQUESTED`), updating both the session and cashier queue immediately.
4. **Late Webhook / Transfer Protection:**
   - If an automatic transfer confirmation or provider webhook arrives after expiration or after basket modification:
     - If the session is still `open`, `Verified`, exact same total, and unpaid -> accepts the payment and closes the session as `paid`.
     - If the amount or basket changed, or the session is already closed -> preserves the transaction as **`NeedsReview`** so customer funds are never lost; if the session is still open, transitions it immediately to **`BasketState.NeedsStaff`** (`PAYMENT_NEEDS_REVIEW`).

---

## 3. Hybrid Vodafone Cash & InstaPay Verification (`transfer-inbox`)

The store phone forwards incoming Vodafone Cash SMS / InstaPay notifications (e.g., via an Android SMS/Notification Forwarder app) to:

```http
POST /api/v1/payments/webhooks/transfer-inbox
X-Transfer-Secret: <Payments:TransferInboxSecret>
Content-Type: application/json

{
  "providerKey": "vodafone_cash",
  "rawMessage": "تم استلام مبلغ 125.00 جنيه من رقم 01012345678 رصيدك الحالي 500 جنيه",
  "externalEventId": "sms-20261130-001"
}
```

### Auto-Matching Rules (Zero False Positives)

- `TransferNotificationParser` parses both **Arabic and English** messages and Arabic-Indic numerals (`٠١٢٣٤٥٦٧٨٩`).
- Outgoing transfer messages (`تم تحويل مبلغ إلى...` / `You sent...`) are automatically rejected.
- **Matching precedence:**
  1. Exact reference code (`SARE-XXXXXX`) + same provider and amount -> **instant auto-confirm**.
  2. Matching sender phone / IPA (submitted by the customer via `SubmitTransferProof`) + same amount -> **instant auto-confirm**.
  3. Unique `pending` transaction across the store with the same provider and amount (unless the admin sets `"requireSenderMatch": true` in `settings_json`) -> **instant auto-confirm**.
  4. **Ambiguous match** (multiple carts expecting the same amount simultaneously): never auto-confirms! Records `ambiguous_match` and broadcasts **`TransferNotificationReceived`** to the cashier queue so staff can confirm the right cart with one tap.

---

## 4. SignalR & REST HTTP Contracts

### SignalR Commands on `/hubs/cart`

| Command | Access | Description |
| --- | --- | --- |
| `GetPaymentMethods(sessionId)` | Joined cart device | Returns enabled kiosk methods, availability flags, and attached customer wallet balance |
| `InitiatePayment(sessionId, request)` | Joined cart device | Starts payment and returns `PaymentInitiationResponse` (transaction + updated session) |
| `SubmitTransferProof(sessionId, paymentId, request)` | Joined cart device | Submits optional sender phone / IPA / reference for transfer matching |
| `CancelPayment(sessionId, paymentId)` | Joined cart device | Cancels a pending payment so the shopper can resume shopping |
| `GetSessionPayment(sessionId)` | Joined cart device | Reads the latest payment attempt for the session |
| `CreateSessionClaimCode(sessionId)` | Joined cart device | Generates an HMAC-SHA256 signed QR claim code (valid 5 minutes) to link a guest cart session to the customer's mobile app |
| `AttachCustomer(sessionId, nfcUid)` | Joined cart device | Attaches a registered customer to an open session via NFC mid-trip |
| `JoinCashierQueueGroup()` / `LeaveCashierQueueGroup()` | `Staff` (`Staff` / `Admin` JWT) | Subscribes to live `CashierPaymentUpdated` and `TransferNotificationReceived` events |

### REST HTTP Endpoints

#### Payment Methods (`PaymentMethodsController` — `/api/v1/payment-methods`)
| Method | Route | Policy / Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/payment-methods?channel=kiosk\|mobile\|topup` | Public | List enabled payment methods for a channel |
| `GET` | `/api/v1/payment-methods/manage` | `Admin` | List all configured payment methods (including disabled) |
| `GET` | `/api/v1/payment-methods/{code}` | `Admin` | Read one payment method's full configuration |
| `POST` | `/api/v1/payment-methods` | `Admin` | Register a new payment method backed by a registered provider |
| `PUT` | `/api/v1/payment-methods/{code}` | `Admin` | Update labels, limits, channels, or `settingsJson` live without restart |
| `PATCH` | `/api/v1/payment-methods/{code}/status` | `Admin` | Enable or disable a payment method immediately |

#### Session Claim, Payments & Receipts (`PaymentsController`)
| Method | Route | Policy / Access | Description |
| --- | --- | --- | --- |
| `POST` | `/api/v1/sessions/{sessionId}/claim` | `[Authorize]` | Claim a guest cart session using `{ "claimCode": "..." }` |
| `GET` | `/api/v1/sessions/{sessionId}/payment-methods` | `[Authorize]` (owner or `Staff`/`Admin`) | List payment methods available for a specific session |
| `POST` | `/api/v1/sessions/{sessionId}/payments` | `[Authorize]` (owner or `Admin`) | Initiate payment for a session |
| `GET` | `/api/v1/sessions/{sessionId}/payments` | `[Authorize]` (owner or `Staff`/`Admin`) | List payment attempts for a session |
| `POST` | `/api/v1/sessions/{sessionId}/payments/{paymentId}/proof` | `[Authorize]` (owner or `Admin`) | Submit transfer proof (Vodafone Cash / InstaPay) |
| `POST` | `/api/v1/sessions/{sessionId}/payments/{paymentId}/cancel` | `[Authorize]` (owner or `Staff`/`Admin`) | Cancel a pending payment |
| `GET` | `/api/v1/payments/{paymentId}` | `[Authorize]` (owner or `Staff`/`Admin`) | Read payment transaction state |
| `GET` | `/api/v1/payments/{paymentId}/receipt` | `[Authorize]` (owner or `Staff`/`Admin`) | Read formatted payment receipt |

#### Cashier Queue & Dispute Review (`PaymentsController`)
| Method | Route | Policy / Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/payments/pending` | `Staff` (`Staff` / `Admin`) | List pending cashier and transfer payments |
| `GET` | `/api/v1/payments/by-reference/{referenceCode}` | `Staff` (`Staff` / `Admin`) | Look up a pending payment by `SARE-XXXXXX` code |
| `POST` | `/api/v1/payments/{paymentId}/confirm` | `Staff` (`Staff` / `Admin`) | Confirm receipt of cash/POS/transfer payment |
| `POST` | `/api/v1/payments/{paymentId}/reject` | `Staff` (`Staff` / `Admin`) | Reject a pending payment |
| `GET` | `/api/v1/payments/needs-review` | `Admin` | List late/mismatched transfers requiring manual resolution |
| `POST` | `/api/v1/payments/{paymentId}/resolve-review` | `Admin` | Resolve a `NeedsReview` transaction |

#### Webhooks & Dev Simulation (`PaymentsController`)
| Method | Route | Policy / Access | Description |
| --- | --- | --- | --- |
| `POST` | `/api/v1/payments/webhooks/transfer-inbox` | `X-Transfer-Secret` | SMS/notification inbox webhook for auto-matching |
| `POST` | `/api/v1/payments/webhooks/{providerKey}` | Provider signature | Unified webhook endpoint for external payment gateways |
| `POST` | `/api/v1/payments/mock/{paymentId}/complete` | Dev (`EnableMockProvider = true`) | Simulate mock payment success (`403` when disabled) |
| `POST` | `/api/v1/payments/mock/{paymentId}/fail` | Dev (`EnableMockProvider = true`) | Simulate mock payment failure (`403` when disabled) |

#### In-App Wallets (`WalletsController` — `/api/v1/wallets`)
| Method | Route | Policy / Access | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/wallets/me?limit=25` | `[Authorize]` | Current customer's balance and recent ledger entries |
| `POST` | `/api/v1/wallets/me/topup` | `[Authorize]` | Initiate self top-up via `instapay`, `vodafone_cash`, `cash`, `pos`, `mock_*` |
| `GET` | `/api/v1/wallets/{userId}?limit=25` | `Staff` (`Staff` / `Admin`) | Inspect a customer's wallet and ledger |
| `POST` | `/api/v1/wallets/{userId}/topup` | `Staff` (`Staff` / `Admin`) | Instant cashier cash top-up with `idempotencyKey` |

---

## 5. Adding a New Payment Gateway (e.g., Paymob / Stripe / Fawry) in 3 Steps

Thanks to `IPaymentMethodHandler` and `PaymentMethodRegistry`, no existing services, hubs, or controllers need changes:

### Step 1: Implement `IPaymentMethodHandler` in `SARE.Infrastructure/Payments/`
```csharp
public sealed class PaymobPaymentHandler(IHttpClientFactory httpFactory, IOptions<PaymobOptions> opts)
    : IPaymentMethodHandler
{
    public string ProviderKey => "paymob";

    public PaymentProviderCapabilities Capabilities { get; } = new(
        IsAsynchronous: true,
        SupportsWebhook: true,
        SupportsTransferProof: false,
        SupportsManualConfirmation: false,
        SupportsWalletTopUp: true,
        SupportsRefund: true);

    public async Task<PaymentInitiationOutcome> InitiateAsync(PaymentInitiationContext ctx, CancellationToken ct)
    {
        // 1. Call Paymob Intention API -> get checkoutUrl & providerOrderId
        // 2. Return ActionType = PaymentActionType.QrUrl, ActionPayload = checkoutUrl
        throw new NotImplementedException();
    }

    public Task<PaymentWebhookParseResult> ParseWebhookAsync(PaymentWebhookContext ctx, CancellationToken ct)
    {
        // 1. Verify HMAC-SHA512 signature from ctx.Headers / query
        // 2. Return PaymentWebhookParseResult(SignatureValid: true, ExternalEventId: ..., TargetStatus: PaymentStatus.Succeeded)
        throw new NotImplementedException();
    }
}
```

### Step 2: Register in `SARE.Infrastructure/Extensions/DependencyInjection.cs`
```csharp
services.AddPaymentMethod<PaymobPaymentHandler>();
```

### Step 3: Enable via Admin HTTP (No Restart Required)
```http
POST /api/v1/payment-methods
Authorization: Bearer <admin-jwt>
Content-Type: application/json

{
  "code": "paymob_card",
  "providerKey": "paymob",
  "nameAr": "بطاقة بنكية (Paymob)",
  "nameEn": "Bank Card (Paymob)",
  "supportsKiosk": true,
  "supportsMobile": true,
  "supportsWalletTopUp": true,
  "settingsJson": "{\"channel\":\"card\"}"
}
```
Incoming callbacks automatically route to `/api/v1/payments/webhooks/paymob`, close the session, and broadcast `SessionUpdated` + `CheckoutSuccess`.

---

## 6. Configuration (`Payments` Section) & Migrations

| Setting | Default | Purpose |
| --- | --- | --- |
| `Payments:DefaultCurrency` | `"EGP"` | Store currency code |
| `Payments:DefaultExpirationSeconds` | `900` | Default pending payment TTL (15 min) |
| `Payments:CashierExpirationSeconds` | `900` | Cashier queue pending payment TTL |
| `Payments:EnableMockProvider` | `false` (`true` in Development) | Enables `mock_instant` / `mock_qr` and mock completion endpoints |
| `Payments:ClaimCodeExpirationSeconds` | `300` | Signed session claim QR TTL (5 min) |
| `Payments:TransferInboxSecret` | `""` | Shared secret verified against `X-Transfer-Secret` header |
| `Payments:ClaimSigningSecret` | `""` | Optional HMAC key for claim codes (falls back to `Jwt:SecretKey`) |

Apply migrations from `backend/`:
```powershell
dotnet ef database update --project SARE.Infrastructure --startup-project SARE.Api
```
