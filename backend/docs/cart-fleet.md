# Smart Cart Fleet, Telemetry & Offline Presence

This document covers smart cart fleet endpoints (`/api/v1/carts`), telemetry and battery protection rules, the unified `CartUpdated` SignalR event, and automatic online-to-offline presence detection shared by both carts and shelves.

For first-time hardware provisioning see [cart-registration.md](cart-registration.md). For shopping session hub commands see [cart-signalr.md](cart-signalr.md).

---

## 1. HTTP Endpoints (`/api/v1/carts`)

| Method | Route | Access | Status Codes | Description |
| --- | --- | --- | --- | --- |
| `POST` | `/api/v1/carts` | `Admin` | `201`, `400`, `401`, `403` | Manually provision a new cart (`Cache-Control: no-store`) |
| `POST` | `/api/v1/carts/{cartId}/rotate-token` | `Admin` | `200`, `401`, `403`, `404` | Rotate a cart's hardware token (`Cache-Control: no-store`); immediately revokes the old token and evicts active SignalR connections from its broadcast groups |
| `GET` | `/api/v1/carts` | `Staff` (`Staff` / `Admin`) | `200`, `401`, `403` | List all carts in the fleet ordered by `lastSeenAt` descending (never-seen last), then `cartId` |
| `GET` | `/api/v1/carts/{cartId}` | `Staff` (`Staff` / `Admin`) | `200`, `401`, `403`, `404` | Read one cart's fleet status, battery, online state, and active session |
| `PATCH` | `/api/v1/carts/{cartId}/status` | `Staff` (`Staff` / `Admin`) | `200`, `400`, `401`, `403`, `404` | Enable or disable a cart (`Active = 0`, `Disabled = 1`) |
| `GET` | `/api/v1/carts/{cartId}/session` | `Staff` (`Staff` / `Admin`) | `200`, `401`, `403`, `404` | Read the currently open session on this cart (`404` if none) |
| `PATCH` | `/api/v1/carts/{cartId}/telemetry` | `X-Cart-Token` | `200`, `400`, `401`, `429` | HTTP alternative to hub `UpdateCartTelemetry` (uniform `401 INVALID_CART_TOKEN` for unknown cart or invalid token; protected by `CartHardwareTelemetry` fixed-window rate limiter via `RateLimiting:CartHardwareTelemetryPermitLimit`, default `60/60s`) |

> Fleet counters for dashboards are served by `GET /api/v1/dashboard/carts/summary` (`Staff` / `Admin`) — see [catalog-dashboard.md](catalog-dashboard.md).

---

## 2. Contracts & Examples

### `CartFleetItemResponse`
Returned by `GET /api/v1/carts`, `GET /api/v1/carts/{cartId}`, `PATCH /api/v1/carts/{cartId}/status`, and broadcast in the `CartUpdated` SignalR event:

```json
{
  "cartId": "e4617fac59cf4be0b3bc745cb5de95ae",
  "status": "active",
  "batteryPct": 82,
  "swVersion": "pi-v1.2",
  "lastSeenAt": "2026-12-01T05:30:00Z",
  "isOnline": true,
  "isLowBattery": false,
  "hasActiveSession": true,
  "activeSessionId": "82cd1b5f-ea3b-4d94-91a2-83a11e735ab1"
}
```

- `status` is lowercase string (`"active"` or `"disabled"`).
- `isOnline` is `true` iff `lastSeenAt != null` and `lastSeenAt >= utcNow - 360s`.
- `isLowBattery` is `true` iff `batteryPct != null` and `batteryPct <= 10`.

### `PATCH /api/v1/carts/{cartId}/status`
```json
{
  "status": 0
}
```
- `0` = `CartStatus.Active`, `1` = `CartStatus.Disabled`.
- Persists the change and broadcasts `CartUpdated` immediately.

### `PATCH /api/v1/carts/{cartId}/telemetry` (and Hub `UpdateCartTelemetry`)
Requires `X-Cart-Token: <hardwareToken>` on HTTP (or a joined hardware connection on `/hubs/cart`). Missing or invalid token returns `401 Unauthorized` (`INVALID_CART_TOKEN`).

```json
{
  "batteryPct": 85,
  "swVersion": "pi-v1.2",
  "status": 0
}
```
- `batteryPct`: optional (`0..100`).
- `swVersion`: optional, max 32 characters.
- `status`: optional (`Active = 0`, `Disabled = 1`).

#### `CartTelemetryResponse`
```json
{
  "cartId": "e4617fac59cf4be0b3bc745cb5de95ae",
  "status": "active",
  "batteryPct": 85,
  "nextReportIntervalSeconds": 120,
  "acknowledgedAt": "2026-12-01T05:30:00Z"
}
```

---

## 3. Battery & Telemetry Cadence Rules (`CartFleetRules`)

| Rule | Value | Behavior |
| --- | --- | --- |
| `LowBatteryThresholdPct` | `<= 10%` | Sets `isLowBattery = true`. When `status` is not explicitly provided in the telemetry packet: if **no active session** is open, the cart automatically transitions to `Disabled`; if an **active session is open**, the cart stays `Active` so the shopper is never interrupted, and automatically flips to `Disabled` when the session closes (`CloseSession` / `Checkout`). Charging back above 10% does **not** auto-enable a disabled cart; `Staff` or `Admin` must explicitly re-enable it via `PATCH /api/v1/carts/{cartId}/status`. |
| `AlertBatteryThresholdPct` | `<= 15%` | Lowers `nextReportIntervalSeconds` to `60` seconds (same cadence when `status == Disabled`) to track charging/drain closely. |
| `ActiveSessionTelemetryIntervalSeconds` | `120` seconds | Cadence returned while a shopping session is open and battery is above `15%`. |
| `IdleTelemetryIntervalSeconds` | `300` seconds | Cadence returned when idle (`Active`, no open session, battery above `15%`). |
| `OfflineThresholdSeconds` | `360` seconds | Maximum age of `lastSeenAt` before `isOnline` becomes `false`. |
| `PresenceCheckIntervalSeconds` | `60` seconds | Background sweep interval for offline transition detection. |

---

## 4. Live `CartUpdated` Broadcast & Unified Hardware Presence Monitor

- **Single Fleet Event (`CartUpdated`):** Whenever a cart is registered, receives telemetry, changes status, opens/closes a session, or goes offline, the server publishes `CartUpdated` (`CartFleetItemResponse`) to:
  1. Dashboard subscribers in `SessionAdmins` (joined via `JoinSessionsGroup` on `/hubs/cart` — `Staff` / `Admin`).
  2. The cart's session-update group (`session_cart_{cartId}`, kept disjoint from `SessionAdmins` to prevent duplicate deliveries; `CheckoutSuccess` targets `cart_{cartId}`).
- **No separate `LowBatteryWarning` event:** Clients read `isLowBattery` and `batteryPct` directly from `CartUpdated`.
- **Automatic Offline Detection (`HardwarePresenceBackgroundService` + `HardwarePresenceTracker`):**
  - Runs as a background worker every `60` seconds covering **both Carts and Smart Shelves**.
  - Performs an initial seed sweep on startup so already-offline devices do not trigger false alerts.
  - Whenever a previously online device transitions from `isOnline == true` to `isOnline == false`, the server broadcasts `CartUpdated` (for carts) or `ShelfUpdated` (for shelves) **once per transition** — it will not re-broadcast until the device reports telemetry (comes back online) and subsequently goes offline again.
  - Each sweep captures its `sweepStartedAtUtc` timestamp before querying the database and skips offline transitions for any device marked online by live telemetry at or after `sweepStartedAtUtc`, preventing stale sweep snapshots from overwriting live `isOnline: true` updates.
