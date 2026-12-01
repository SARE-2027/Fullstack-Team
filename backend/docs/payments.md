# نظام الدفع والمحفظة القابل للتوسع — SARE Payments Guide

نظام الدفع في SARE مصمم بنمط **Plugin / Strategy + Hybrid DB Registry** ليعمل فورًا بدون الحاجة لحسابات تجار مدفوعة (عبر **كاشير Cash/POS + محفظة داخلية + فودافون كاش + إنستا باي + محاكي Demo**)، مع إمكانية إضافة أي بوابة دفع خارجية مستقبلاً (**Paymob / Stripe / Fawry / Apple Pay**) في 3 خطوات فقط دون تعديل سطر واحد في `PaymentService` أو `SessionService` أو `CartHub`.

---

## 1. طرق الدفع الجاهزة افتراضيًا

يتم زرع هذه الطرق تلقائيًا في جدول `payment_methods` عبر `DbInitializer.SeedDefaultPaymentMethodsAsync`، ويمكن للأدمن تفعيل/تعطيل أو تعديل أسماء أو ترتيب أو رقم فودافون كاش أو عنوان إنستا باي أي طريقة **فوريًا بدون إعادة تشغيل السيرفر**:

| Code | ProviderKey | الاستخدام | التدفق |
|---|---|---|---|
| `wallet` | `wallet` | محفظة التطبيق (للعملاء المسجلين فقط) | خصم فوري بضغطة واحدة (بدون PIN) مع قيد محاسبي في `wallet_ledger_entries` وإغلاق فوري للجلسة. |
| `instapay` | `instapay` | إنستا باي (`ipa` / `paymentLink` من `settings_json`) | يعرض QR + عنوان IPA + كود مرجع `SARE-XXXXXX` للملاحظات. يتأكد تلقائيًا عبر `transfer-inbox` أو بضغطة من الكاشير. |
| `vodafone_cash` | `vodafone_cash` | فودافون كاش (`merchantPhone` من `settings_json`) | يعرض QR بكود USSD جاهز (`tel:*9*7*{merchant}*{amount}#` للمبالغ الصحيحة) + كود مرجع. يتأكد تلقائيًا عبر `transfer-inbox` أو بضغطة من الكاشير. |
| `cash` | `cashier` | كاش عند الكاشير | يولّد كود قصير `SARE-XXXXXX` + QR ويظهر لحظيًا في طابور الكاشير عبر SignalR حتى يؤكد الموظف. |
| `pos` | `cashier` | بطاقة بنكية (POS) عند الكاشير | نفس تدفق الكاشير مع تمييز وسيلة الدفع بالماكينة. |
| `mock_instant` | `mock` | دفع تجريبي فوري | ينجح لحظيًا للـ Demo والاختبار (يختفي تلقائيًا عند `Payments:EnableMockProvider = false`). |
| `mock_qr` | `mock` | دفع تجريبي QR | يولّد معاملة معلّقة تُحسم عبر `/api/v1/payments/mock/{id}/complete` أو `/fail`. |

---

## 2. أمان السلة الذكية أثناء الدفع (Smart Cart Guards)

1. **شروط بدء الدفع (`InitiatePayment`):**
   - الجلسة `open` وبحالة `BasketState = Verified`.
   - `PendingWeightG == 0` ولا توجد حركات معلّقة أو طلبات إزالة (`RemovalRequestedAt == null`).
   - الوزن الفعلي على الميزان يقع ضمن نطاق سماحية الأصناف الموجودة `Inside`.
   - إجمالي الفاتورة `TotalMinor > 0` (الجلسة الفارغة تُغلق بـ `CloseSession` بدون دفع).
   - لا توجد دفعة `pending` نشطة (يجب إلغاؤها أولاً) ولا دفعة `succeeded` سابقة.
2. **منع الدفع المزدوج على مستوى PostgreSQL:**
   - `ux_payment_transactions_pending_session`: معاملة معلّقة واحدة فقط لكل جلسة.
   - `ux_payment_transactions_succeeded_session`: معاملة ناجحة واحدة فقط لكل جلسة.
   - `ux_payment_transactions_idempotency_key`: منع تكرار المعاملات عند إعادة إرسال نفس `idempotencyKey`.
3. **إلغاء تلقائي عند تعديل السلة:**
   - عند وصول أي حركة سلة (`ReportCartMovement`) أو طلب إزالة (`RemoveSessionItem`) أو طلب مساعدة (`RequestStaff`) أثناء وجود دفع `pending`، يُلغى الدفع المعلّق تلقائيًا (`BASKET_MODIFIED` / `REMOVAL_REQUESTED` / `STAFF_REVIEW_REQUESTED`) ويُحدّث طابور الكاشير والسيشن فورًا.
4. **حماية التأكيد / الـ Webhook المتأخر:**
   - إذا وصل تأكيد تحويل تلقائي أو Webhook بعد انتهاء المهلة أو بعد تعديل السلة:
     - إن كانت الجلسة لا تزال `open` و`Verified` بنفس المبلغ بالضبط ولم تُدفع سابقًا ← يُقبل الدفع وتُغلق الجلسة كـ `paid`.
     - إن تغيّر المبلغ أو السلة أو أُغلقت الجلسة ← تُحفظ المعاملة بحالة **`NeedsReview`** ولا تضيع أموال العميل، وإذا كانت الجلسة لا تزال مفتوحة تتحول فورًا إلى **`BasketState.NeedsStaff`** (`PAYMENT_NEEDS_REVIEW`).

---

## 3. التحقق الهجين لفودافون كاش وإنستا باي (Transfer Inbox)

يستقبل السيرفر رسائل SMS فودافون كاش وإشعارات إنستا باي من هاتف المتجر (عبر تطبيق Android SMS/Notification Forwarder) على:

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

### قواعد المطابقة التلقائية (Zero False Positives)
- يدعم المحلّل (`TransferNotificationParser`) اللغتين **العربية والإنجليزية** والأرقام العربية (`٠١٢٣٤٥٦٧٨٩`).
- يرفض أي رسالة تحويل صادر (`تم تحويل مبلغ إلى...` / `You sent...`) تلقائيًا.
- **ترتيب المطابقة:**
  1. تطابق كود المرجع (`SARE-XXXXXX`) + نفس المزود والمبلغ ← **تأكيد تلقائي فوري**.
  2. تطابق رقم المرسل / عنوان IPA (الذي أرسله العميل في `SubmitTransferProof`) + نفس المبلغ ← **تأكيد تلقائي فوري**.
  3. وجود معاملة `pending` وحيدة فقط في السوبرماركت بنفس المزود والمبلغ (ما لم يفعّل الأدمن `"requireSenderMatch": true` في `settings_json`) ← **تأكيد تلقائي فوري**.
  4. **التباس (أكثر من عربة بنفس المبلغ في نفس اللحظة):** لا يؤكد تلقائيًا أبدًا! يسجلها `ambiguous_match` ويبث حدث **`TransferNotificationReceived`** فورًا لطابور الكاشير ليؤكد الموظف المعاملة الصحيحة بضغطة واحدة.

---

## 4. واجهات الـ API و SignalR

### أوامر SignalR على `/hubs/cart`

| الأمر | الصلاحية | الوظيفة |
|---|---|---|
| `GetPaymentMethods(sessionId)` | جهاز العربة المنضم | يرجّع الطرق المتاحة للكيوسك + صلاحية كل طريقة + رصيد المحفظة إن كان العميل مسجلاً |
| `InitiatePayment(sessionId, request)` | جهاز العربة المنضم | يبدأ الدفع ويرجع `PaymentTransactionResponse` + `CartSummaryResponse` |
| `SubmitTransferProof(sessionId, paymentId, request)` | جهاز العربة المنضم | يُبلغ الكاشير أن العميل أتم التحويل مع رقم المرسل/العملية اختياريًا |
| `CancelPayment(sessionId, paymentId)` | جهاز العربة المنضم | يلغي محاولة الدفع المعلّقة ليكمل العميل التسوق |
| `GetSessionPayment(sessionId)` | جهاز العربة المنضم | يقرأ أحدث محاولة دفع للجلسة |
| `CreateSessionClaimCode(sessionId)` | جهاز العربة المنضم | يولّد كود QR موقّع بـ HMAC-SHA256 (5 دقائق) لربط جلسة ضيف بتطبيق موبايل العميل |
| `AttachCustomer(sessionId, nfcUid)` | جهاز العربة المنضم | يربط عميلًا بالجلسة المفتوحة عبر NFC أثناء التسوق |
| `JoinCashierQueueGroup()` / `LeaveCashierQueueGroup()` | Staff / Admin JWT | الاشتراك في أحداث `CashierPaymentUpdated` و`TransferNotificationReceived` اللحظية |

### مسارات REST HTTP

#### قراءة الطرق وإدارتها
- `GET /api/v1/payment-methods?channel=kiosk|mobile|topup` (عام)
- `GET /api/v1/sessions/{sessionId}/payment-methods` (مالك الجلسة أو Staff/Admin)
- `GET /api/v1/payment-methods/manage` (`Admin` — كل الطرق حتى المعطّلة)
- `GET /api/v1/payment-methods/{code}` (`Admin` — تفاصيل طريقة دفع محددة)
- `POST /api/v1/payment-methods` (`Admin`)
- `PUT /api/v1/payment-methods/{code}` (`Admin` — لتغيير رقم فودافون كاش أو عنوان إنستا باي أو الحدود فورًا)
- `PATCH /api/v1/payment-methods/{code}/status` (`Admin` — تفعيل/تعطيل فوري)

#### الدفع وربط الجلسات والإيصالات
- `POST /api/v1/sessions/{sessionId}/claim` (`Authorize` — `{ "claimCode": "..." }`)
- `POST /api/v1/sessions/{sessionId}/payments` (`Authorize`: مالك الجلسة أو Admin)
- `GET /api/v1/sessions/{sessionId}/payments` (المالك أو Staff/Admin)
- `POST /api/v1/sessions/{sessionId}/payments/{paymentId}/proof` (المالك أو Admin)
- `POST /api/v1/sessions/{sessionId}/payments/{paymentId}/cancel` (المالك أو Staff/Admin)
- `GET /api/v1/payments/{paymentId}` و`GET /api/v1/payments/{paymentId}/receipt` (المالك أو Staff/Admin)

#### المحفظة الداخلية (In-App Wallet)
- `GET /api/v1/wallets/me?limit=25` (العميل: الرصيد + سجل الـ Ledger)
- `POST /api/v1/wallets/me/topup` (العميل: شحن المحفظة عبر `instapay`, `vodafone_cash`, `cash`, `pos`, `mock_*`)
- `GET /api/v1/wallets/{userId}` (`Staff` / `Admin`)
- `POST /api/v1/wallets/{userId}/topup` (`Staff` / `Admin`: شحن كاش فوري بـ `idempotencyKey`)

#### الكاشير والمراجعة الإدارية
- `GET /api/v1/payments/pending` (`Staff` / `Admin`)
- `GET /api/v1/payments/by-reference/{referenceCode}` (`Staff` / `Admin`)
- `POST /api/v1/payments/{paymentId}/confirm` (`Staff` / `Admin`)
- `POST /api/v1/payments/{paymentId}/reject` (`Staff` / `Admin`)
- `GET /api/v1/payments/needs-review` (`Admin`)
- `POST /api/v1/payments/{paymentId}/resolve-review` (`Admin`)

#### Webhooks والمحاكاة
- `POST /api/v1/payments/webhooks/transfer-inbox` (`X-Transfer-Secret`)
- `POST /api/v1/payments/webhooks/{providerKey}` (مسار موحّد لأي بوابة خارجية مستقبلية)
- `POST /api/v1/payments/mock/{paymentId}/complete` و`/fail` (يعمل فقط عند `Payments:EnableMockProvider = true`)

---

## 5. إزاي تضيف طريقة دفع جديدة مستقبلاً (Paymob / Stripe / Fawry) في 3 خطوات

بفضل عقد `IPaymentMethodHandler` و`PaymentMethodRegistry`، لا تحتاج لتعديل أي سطر في `PaymentService` أو `SessionService` أو `CartHub` أو Controllers:

### الخطوة 1: أنشئ Handler جديد في `SARE.Infrastructure/Payments/`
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

### الخطوة 2: سجّله بسطر واحد في `SARE.Infrastructure/Extensions/DependencyInjection.cs`
```csharp
services.AddPaymentMethod<PaymobPaymentHandler>();
```

### الخطوة 3: أضف الطريقة من لوحة الأدمن (بدون Restart!)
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
وسيستقبل السيرفر تلقائيًا Webhooks البوابة الجديدة على `/api/v1/payments/webhooks/paymob` ويغلق الجلسة ويبث `SessionUpdated` و`CheckoutSuccess` تلقائيًا!

---

## 6. الإعدادات وتحديث قاعدة البيانات

تطبيق الـ Migration على PostgreSQL:
```powershell
dotnet ef database update --project SARE.Infrastructure --startup-project SARE.Api
```

الإعدادات في `appsettings.json` (تُضبط الأسرار في User Secrets أو Environment Variables في Production):
- `Payments:DefaultCurrency`: الافتراضي `"EGP"`.
- `Payments:EnableMockProvider`: `true` في `appsettings.Development.json` و`false` في `appsettings.json` (يمكن تفعيله مؤقتًا بـ `Payments__EnableMockProvider=true` وقت العرض).
- `Payments:TransferInboxSecret`: السر المشترك في Header `X-Transfer-Secret`.
- `Payments:ClaimSigningSecret`: اختياري (يستخدم `Jwt:SecretKey` تلقائيًا إن لم يُحدد).
