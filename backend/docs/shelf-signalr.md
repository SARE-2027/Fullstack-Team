# Smart Shelf SignalR, Telemetry & HTTP Contract

SignalR endpoint: `/hubs/shelf`.
Smart shelves (ESP32 + Load Cell + battery) use the same SHA-256 **Hardware Token** security and synchronization model as smart carts ([cart-signalr.md](cart-signalr.md)), while `Staff` and `Admin` monitor stock, alerts, and shelf health in real time over SignalR and HTTP with JWT.

---

## 1. Provisioning & Connection

1. A shelf can be provisioned in two ways:
   - **Manual (`Admin` HTTP):** `POST /api/v1/shelves` (`Admin` policy, returns `201 Created` with `Cache-Control: no-store`).
   - **Self-provisioning (SignalR):** An `Admin` opens the registration gate via `SetShelfRegistrationOpen(true)`, the shelf invokes `RegisterShelf(request)`, and the `Admin` closes the gate via `SetShelfRegistrationOpen(false)`. The gate uses `IDistributedCache` (`ShelfRegistrationGate`), is closed by default, and automatically expires after `15` minutes (`DefaultOpenDuration`) if left open.
2. The shelf persists `shelfId` and the raw `hardwareToken` locally (the raw token is returned once on creation and stored server-side as a SHA-256 hash only).
3. On every boot or reconnect, the shelf invokes `JoinShelfGroup(shelfId, hardwareToken)`. The server returns `ShelfSummaryResponse` including **`lastMovementSequence`** and **`nextSequence`** so the device resumes sequencing cleanly without `SEQUENCE_GAP` errors after power loss or restarts.

---

## 2. `ShelfHub` Commands (`/hubs/shelf`)

### Hardware Device Commands

All commands except `RegisterShelf` require a prior `JoinShelfGroup` on the same connection.

| Method | Arguments | Return |
| --- | --- | --- |
| `RegisterShelf` | `{ label?, variantId?, lowStockThreshold?, swVersion? }` (`[AllowAnonymous]` while gate is open) | `ShelfRegistrationResponse` (`shelfId`, `hardwareToken`, `status`, `label`, `variantId`, `lowStockThreshold`, `swVersion`) |
| `JoinShelfGroup` | `shelfId` (max 32 chars), `hardwareToken` | `ShelfSummaryResponse` (with `lastMovementSequence` and `nextSequence`); switching shelves leaves the previous one |
| `LeaveShelfGroup` | `shelfId` | `void` (unsubscribes and clears bound shelf credentials from the connection) |
| `UpdateShelfTelemetry` | `{ currentWeightG?, batteryPct?, swVersion?, status? }` (`status` accepts `Active` or `Disabled` only) | `ShelfTelemetryResponse` (`nextReportIntervalSeconds`: `60` when `batteryPct <= 15` or `Disabled`, else `300`; `hasWeightDrift` when weight diverges from expected stock) |
| `ReportShelfMovement` | `{ eventId, sequence, weightBeforeG, weightAfterG, isStable, occurredAtUtc }` (`occurredAtUtc` must be UTC ending in `Z`) | `ShelfMovementResult` (`eventId`, `nextSequence`, `movement`, `shelf`) |

> Invalid or rotated credentials fail with `INVALID_SHELF_TOKEN` (same message for unknown shelf IDs to avoid shelf enumeration), and rotating a shelf token immediately evicts active SignalR connections from its broadcast group. Validation errors preserve field-level messages in `HubException`. Duplicate `eventId` retries are idempotent; out-of-order sequences fail with `SEQUENCE_GAP`.

### Dashboard & Supervisor Subscriptions (JWT)

| Method | Policy | Description |
| --- | --- | --- |
| `SetShelfRegistrationOpen(bool open)` / `GetShelfRegistrationOpen()` | `Admin` | Open/close or inspect the anonymous `RegisterShelf` gate |
| `JoinShelvesGroup()` / `LeaveShelvesGroup()` | `Staff` (`Staff` / `Admin`) | Subscribe/unsubscribe to real-time updates and alerts for all shelves (tracks `ShelfAdminsJoined` on the connection to avoid duplicate delivery if the same connection also joins a shelf group) |

---

## 3. Real-Time Server Events (Server -> Clients)

- **`ShelfUpdated`** (`ShelfSummaryResponse`): Sent on weight/stock updates, status changes, variant assignment, cart correlation, telemetry, automatic overdue expiry, or offline transition detected by `HardwarePresenceBackgroundService` (includes `isOnline`, `isLowStock`, `hasWeightDrift`).
- **`ShelfMovementUpdated`** (`ShelfMovementResponse`): Sent when a new movement is recorded or its resolution state changes (`MatchedToCart`, `ReturnedToShelf`, `Resolved`).
- **`LowShelfStockWarning`**: `{ shelfId, label, variantId, estimatedQuantity, threshold }` — edge-triggered once when `Active` shelf stock drops to `<= lowStockThreshold` until it recovers above the threshold.
- **`ShelfAnomalyDetected`**: `{ shelfId, label, movementType, weightDeltaG, reasonCode }` — sent on `Anomaly`, `ForeignObject`, or active telemetry weight drift (`TELEMETRY_WEIGHT_DRIFT`).
- **`LowShelfBatteryWarning`**: `{ shelfId, batteryPct }` — edge-triggered once when battery drops to `<= 10%` until it recovers above the threshold.

---

## 4. Weight Rules, Classification & Cart Correlation

- **Variant binding:** The product variant is resolved server-side from `shelf.variantId` (devices never send barcodes or prices).
- **Tolerance policy:** Uses the same `CartWeightPolicy` as carts (`Product.WeightTolerancePercent` override or `CartMovement:DefaultWeightTolerancePercent = 3%`), capped at `(unitWeightG - 1) / 2` when estimating integer quantity `k` so tolerance bands of `k` and `k + 1` units never overlap.
- **Automatic movement classification:**
  - `Active` + weight decrease matching `k` units -> `Pickup` (`Pending`, `remainingQuantity = k`).
  - `Active` + weight decrease not matching any integer multiple -> `Anomaly` (`RequiresAttention`, `WEIGHT_MISMATCH`).
  - `Active` + weight increase matching `k` units -> `Return` (`Resolved`); closes the oldest open `Pending` pickup(s) on the same shelf as `ReturnedToShelf` **without modifying `MatchedToCart` records**.
  - `Active` + weight increase not matching any integer multiple -> `ForeignObject` (`RequiresAttention`, `FOREIGN_OBJECT`) **without increasing estimated stock**.
  - `Restocking` + any weight change -> `Restock` (`Resolved`) and recalculates estimated stock from the measured weight.
- **Resolving anomalies & overdue pickups:**
  - `RequiresAttention` -> `Resolved`: automatically when weight returns to expected, when exiting `Restocking`, when reassigning the variant (`VARIANT_REASSIGNED`), or manually via `POST .../reconcile` or `POST .../movements/{movementId}/resolve`.
  - Overdue `Pending` pickups (`isOverdue == true`): resolved manually via `POST .../movements/{movementId}/resolve` or `POST .../reconcile?includeOverduePickups=true`, or automatically by `ShelfMaintenanceBackgroundService` after `Shelf:OverdueAutoExpireSeconds` (default `86400` seconds = 24h; `0` disables auto-expiry), broadcasting both `ShelfUpdated` and `ShelfMovementUpdated`.
- **Multi-cart & partial correlation:** Every correlation link is persisted in `ShelfMovementMatches` (`matches` in `ShelfMovementResponse`), supporting multiple carts picking from the same shelf. If part of a pickup matches a cart and the remainder is returned to the shelf, the movement transitions to `Resolved` (`PARTIALLY_MATCHED_AND_RETURNED`). When `Shelf:UseBackgroundCorrelation = true`, correlation executes asynchronously via `ShelfCorrelationWorker`.
- **Frontend display states (`resolutionStatus` & `isOverdue`):**
  - `Pending` with `isOverdue == false`: picked up within the last `180` seconds (`Shelf:CorrelationWindowSeconds`).
  - `Pending` with `isOverdue == true` or `RequiresAttention`: highlight for staff follow-up.
  - `MatchedToCart` / `ReturnedToShelf` / `Resolved`: settled movements.

---

## 5. HTTP Endpoints (`/api/v1/shelves`)

| Method | Endpoint | Policy / Auth | Description |
| --- | --- | --- | --- |
| `POST` | `/api/v1/shelves` | `Admin` | Manually register a shelf (`201 Created`, `Cache-Control: no-store`, broadcasts `ShelfUpdated`) |
| `POST` | `/api/v1/shelves/{shelfId}/rotate-token` | `Admin` | Rotate a shelf's hardware token (`200 OK`, `Cache-Control: no-store`); immediately revokes the previous token and evicts active SignalR connections from `shelf_{shelfId}` |
| `PUT` | `/api/v1/shelves/{shelfId}/variant` | `Admin` | Assign/change variant, low-stock threshold, and label (closes previous variant's open movements) |
| `GET` | `/api/v1/shelves` | `Staff` (`Staff` / `Admin`) | Paged shelf list (`?page=&pageSize=&status=&lowStockOnly=&onlineOnly=&search=`) returning `PagedResponse<ShelfSummaryResponse>` |
| `GET` | `/api/v1/shelves/{shelfId}` | `Staff` (`Staff` / `Admin`) | Single shelf summary, stock, and health |
| `PATCH` | `/api/v1/shelves/{shelfId}/status` | `Staff` (`Staff` / `Admin`) | Update shelf status (`Active` / `Disabled` / `Restocking`) |
| `POST` | `/api/v1/shelves/{shelfId}/reconcile` | `Staff` (`Staff` / `Admin`) | Recalibrate stock and close open anomalies (`?includeOverduePickups=true` also closes overdue pickups) |
| `POST` | `/api/v1/shelves/{shelfId}/movements/{movementId}/resolve` | `Staff` (`Staff` / `Admin`) | Manually resolve an overdue `Pending` or `RequiresAttention` movement |
| `GET` | `/api/v1/shelves/{shelfId}/movements` | `Staff` (`Staff` / `Admin`) | Shelf movement log (`?pendingOnly=true&overdueOnly=true&limit=100`) |
| `PATCH` | `/api/v1/shelves/{shelfId}/telemetry` | `X-Shelf-Token` | HTTP telemetry alternative (protected by `ShelfHardwareTelemetry` fixed-window rate limiter per `shelfId:remoteIp`) |
| `GET` | `/api/v1/dashboard/shelves/summary` | `Staff` (`Staff` / `Admin`) | Dashboard shelf, stock, battery, and anomaly counters |

---

## 6. Configuration (`Shelf` Section) & Migrations

| Setting | Default | Purpose |
| --- | --- | --- |
| `Shelf:CorrelationWindowSeconds` | `180` | Window during which a pickup remains eligible for cart correlation before becoming overdue |
| `Shelf:OfflineThresholdSeconds` | `360` | Maximum `lastSeenAt` age before `isOnline` becomes `false` |
| `Shelf:DefaultTelemetryIntervalSeconds` | `300` | Normal telemetry cadence |
| `Shelf:AlertTelemetryIntervalSeconds` | `60` | Telemetry cadence when `Disabled` or battery `<= 15%` |
| `Shelf:LowBatteryThresholdPct` | `10` | Threshold for `LowShelfBatteryWarning` |
| `Shelf:AlertBatteryThresholdPct` | `15` | Threshold for faster telemetry cadence |
| `Shelf:OverdueAutoExpireSeconds` | `86400` | Auto-expire overdue pickups after 24h (`0` disables) |
| `Shelf:MaintenanceIntervalSeconds` | `600` | Interval for `ShelfMaintenanceBackgroundService` |
| `Shelf:UseBackgroundCorrelation` | `true` | Process shelf-to-cart correlation asynchronously via `ShelfCorrelationWorker` |
| `Shelf:TelemetryRateLimitPerMinute` | `60` | Per-shelf/IP HTTP telemetry rate limit (`0` disables) |

Apply PostgreSQL migrations from the repository root:
```powershell
dotnet ef database update --project backend/SARE.Infrastructure --startup-project backend/SARE.Api
```
