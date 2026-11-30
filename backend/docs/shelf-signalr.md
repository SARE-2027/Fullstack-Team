# Smart Shelf SignalR & Telemetry Contract

SignalR endpoint: `/hubs/shelf`.
تستخدم الرفوف الذكية (ESP32 + Load Cell + بطارية) نفس أسلوب أمان ومزامنة العربات ([cart-signalr.md](cart-signalr.md)) عبر **Hardware Token** بـ SHA-256 hash، بينما يتابع الأدمن والموظفون الرفوف والمخزون والتنبيهات لحظيًا عبر SignalR وHTTP بـ JWT.

## 1. التجهيز والاتصال (Provisioning & Connection)

1. يمكن تجهيز الرف بطريقتين:
   - **يدويًا من الأدمن:** `POST /api/v1/admin/shelves` (يتطلب Admin JWT، يحمل `Cache-Control: no-store`).
   - **عبر الـ Hub:** يفتح الأدمن التسجيل عبر `SetShelfRegistrationOpen(true)`، وينادي الرف `RegisterShelf(request)`، ثم يغلق الأدمن البوابة بـ `SetShelfRegistrationOpen(false)`. البوابة في ذاكرة السيرفر فقط ومغلقة افتراضيًا.
2. يحفظ الرف `shelfId` و`hardwareToken` محليًا (التوكن الأصلي يظهر مرة واحدة عند الإنشاء فقط).
3. عند كل تشغيل أو إعادة اتصال، ينادي الرف `JoinShelfGroup(shelfId, hardwareToken)` فيرجع له السيرفر `ShelfSummaryResponse` شاملًا **`lastMovementSequence`** و**`nextSequence`** ليكمل التسلسل دون فجوات (`SEQUENCE_GAP`) حتى بعد انقطاع الكهرباء أو إعادة التشغيل.

## 2. أوامر الـ ShelfHub (`/hubs/shelf`)

### أوامر الهاردوير (Device Commands)

| Method | Arguments | Return |
| --- | --- | --- |
| `RegisterShelf` | `{ label?, variantId?, lowStockThreshold?, swVersion? }` (مجهول الهوية بشرط فتح البوابة) | `ShelfRegistrationResponse` (`shelfId`, `hardwareToken`, ...) |
| `JoinShelfGroup` | `shelfId`, `hardwareToken` | `ShelfSummaryResponse` (مع `lastMovementSequence` و`nextSequence`) |
| `LeaveShelfGroup` | `shelfId` | `void` (يفصل القناة ويعطل أوامر الاتصال) |
| `UpdateShelfTelemetry` | `{ currentWeightG?, batteryPct?, swVersion?, status? }` (`status` يقبل `Active` أو `Disabled` فقط) | `ShelfTelemetryResponse` (`nextReportIntervalSeconds`: `60` عند `batteryPct <= 15` أو `Disabled`، وإلا `300`، و`hasWeightDrift` عند انحراف الوزن عن المخزون المتوقع) |
| `ReportShelfMovement` | `{ eventId, sequence, weightBeforeG, weightAfterG, isStable, occurredAtUtc }` (يجب أن يكون `occurredAtUtc` بتوقيت UTC وينتهي بـ `Z`) | `ShelfMovementResult` (`eventId`, `nextSequence`, `movement`, `shelf`) |

> ملاحظة: بوابة تسجيل الرفوف (`ShelfRegistrationGate`) تعمل عبر `IDistributedCache` (ومقفولة افتراضيًا)، وتنبيهات البطارية والمخزون تُرسل مرة واحدة عند الانتقال لحالة الخطر حتى يتعافى الرف فوق الحد.

### أوامر الداشبورد والمشرفين (Admin / Staff)

| Method | Policy | Role |
| --- | --- | --- |
| `SetShelfRegistrationOpen(bool open)` / `GetShelfRegistrationOpen()` | `Admin` | فتح/إغلاق بوابة تسجيل الرفوف الجديدة |
| `JoinShelvesGroup()` / `LeaveShelvesGroup()` | `CatalogRead` (`Admin`, `Staff`) | الاشتراك في بث التحديثات والتنبيهات اللحظية لكل الرفوف |

## 3. أحداث البث اللحظية للداشبورد (Server -> Clients)

- `ShelfUpdated` (`ShelfSummaryResponse`): عند تحديث الوزن، المخزون، الحالة، الربط بسلة، التليمتري، أو انتهاء الصلاحية التلقائي (ويشمل `hasWeightDrift`).
- `ShelfMovementUpdated` (`ShelfMovementResponse`): عند تسجيل حركة جديدة أو تغيير حالتها (`MatchedToCart` / `ReturnedToShelf` / `Resolved`).
- `LowShelfStockWarning`: `{ shelfId, label, variantId, estimatedQuantity, threshold }` عند وصول المخزون لـ `<= lowStockThreshold` في وضع `Active`.
- `ShelfAnomalyDetected`: `{ shelfId, label, movementType, weightDeltaG, reasonCode }` عند تسجيل `Anomaly` أو `ForeignObject`، أو عند رصد انحراف وزن في التليمتري النشط (`TELEMETRY_WEIGHT_DRIFT`).
- `LowShelfBatteryWarning`: `{ shelfId, batteryPct }` عند انخفاض البطارية لـ `<= 10%`.

## 4. قواعد الوزن وتحليل الحركات

- يُحدد المنتج من `shelf.variantId` في قاعدة البيانات (الهاردوير لا يرسل باركود أو سعر).
- **السماحية:** يستخدم الرف نفس سياسة السماحية المعتمدة للمنتج عبر `CartWeightPolicy` (`Product.WeightTolerancePercent` المحددة من الأدمن، أو الافتراضي `CartMovement:DefaultWeightTolerancePercent = 3%`)، وبحد أقصى `(unitWeightG - 1) / 2` لحساب مضاعفات `k` قطعة حتى لا يتداخل وزن `k` مع `k + 1`.
- **تصنيف الحركة تلقائيًا:**
  - `Active` + وزن نقص وطابق `k` قطعة ← `Pickup` (`Pending`, `remainingQuantity = k`).
  - `Active` + وزن نقص ولم يطابق ← `Anomaly` (`RequiresAttention`, `WEIGHT_MISMATCH`).
  - `Active` + وزن زاد وطابق `k` قطعة ← `Return` (`Resolved`)، ويُغلق أقدم `Pickup` مفتوح بحالة `Pending` على نفس الرف بتحويله إلى `ReturnedToShelf` **دون المساس بسجلات `MatchedToCart`**.
  - `Active` + وزن زاد ولم يطابق ← `ForeignObject` (`RequiresAttention`, `FOREIGN_OBJECT`) **دون زيادة المخزون**.
  - `Restocking` + أي تغير وزن ← `Restock` (`Resolved`) ويعيد حساب المخزون.
- **إغلاق تنبيهات الشذوذ والسحوبات المتأخرة:**
  - `RequiresAttention` → `Resolved`: تلقائيًا عند عودة الوزن للطبيعي، أو عند الخروج من `Restocking`، أو عند تغيير المنتج (`VARIANT_REASSIGNED`)، أو يدويًا عبر `POST .../reconcile` أو `POST .../movements/{movementId}/resolve`.
  - `Pending` المتأخرة (`isOverdue == true`): تُغلق يدويًا عبر `POST .../movements/{movementId}/resolve` أو `POST .../reconcile?includeOverduePickups=true`، أو تلقائيًا عبر `ShelfMaintenanceBackgroundService` بعد `Shelf:OverdueAutoExpireSeconds` (الافتراضي `86400` ثانية = 24 ساعة، و`0` يعطّل الإغلاق التلقائي) مع بث `ShelfUpdated` و`ShelfMovementUpdated`.
- **ربط السلة المتعدد والجزئي:** تُحفظ كل علاقة ربط في `ShelfMovementMatches` (`matches` في `ShelfMovementResponse`) مع دعم الربط بأكثر من سلة، وإذا رُبط جزء من السحب بسلة وأُعيد الباقي للرف تصبح الحالة `Resolved` بالسبب `PARTIALLY_MATCHED_AND_RETURNED`. يتم الربط غير متزامنًا في الخلفية عبر `ShelfCorrelationWorker` عندما `Shelf:UseBackgroundCorrelation = true`.
- **حالات العرض في الفرونت إند (`resolutionStatus` و`isOverdue`):**
  - `Pending` مع `isOverdue == false`: سُحب خلال آخر `180` ثانية (`Shelf:CorrelationWindowSeconds`).
  - `Pending` مع `isOverdue == true` أو `RequiresAttention`: يُميّز باللون الأحمر للمتابعة.
  - `MatchedToCart` / `ReturnedToShelf` / `Resolved`: حركات محسومة (تُربط تلقائيًا عند دخول الصنف إلى السلة عبر `ShelfCorrelationService`).

## 5. مسارات HTTP

| Endpoint | Auth | الغرض |
| --- | --- | --- |
| `POST /api/v1/admin/shelves` | `Admin` | تسجيل رف يدويًا (`Cache-Control: no-store`) |
| `PUT /api/v1/admin/shelves/{shelfId}/variant` | `Admin` | ربط/تغيير المنتج وحد التنبيه واسم الرف (يغلق حركات المنتج السابق المفتوحة) |
| `GET /api/v1/admin/shelves` | `Admin`, `Staff` | عرض صفحة رفوف (`?page=&pageSize=&status=&lowStockOnly=&onlineOnly=&search=`) بصيغة `PagedResponse<ShelfSummaryResponse>` |
| `GET /api/v1/admin/shelves/{shelfId}` | `Admin`, `Staff` | عرض تفاصيل رف واحد وحالته ومخزونه |
| `PATCH /api/v1/admin/shelves/{shelfId}/status` | `Admin`, `Staff` | تغيير الحالة (`Active` / `Disabled` / `Restocking`) |
| `POST /api/v1/admin/shelves/{shelfId}/reconcile` | `Admin`, `Staff` | إعادة معايرة المخزون وإغلاق الشذوذ (`?includeOverduePickups=true` لإغلاق المتأخرة) |
| `POST /api/v1/admin/shelves/{shelfId}/movements/{movementId}/resolve` | `Admin`, `Staff` | إغلاق حركة `Pending` متأخرة أو `RequiresAttention` يدويًا |
| `GET /api/v1/admin/shelves/{shelfId}/movements` | `Admin`, `Staff` | سجل حركات الرف (`?pendingOnly=true` / `?overdueOnly=true` / `?limit=100`) |
| `PATCH /api/shelves/{shelfId}/telemetry` | `X-Shelf-Token` | بديل HTTP للتليمتري (محمي بـ Rate Limiter عبر `Shelf:TelemetryRateLimitPerMinute`) |
| `GET /api/v1/dashboard/shelves/summary` | `Admin`, `Staff` | إحصائيات الرفوف والمخزون والتنبيهات للداشبورد |

## 6. ترقية قاعدة البيانات (PostgreSQL)

```powershell
dotnet ef database update --project backend/SARE.Infrastructure --startup-project backend/SARE.Api
```
