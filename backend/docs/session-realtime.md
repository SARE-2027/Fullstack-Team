# Session HTTP reads and live updates

See [cart-movements.md](cart-movements.md) for the current movement-based contract,
confirmed basket presence, pending item evidence and scanner/physical reconciliation.
All HTTP session routes require a Staff or Admin JWT; cart devices communicate over `/hubs/cart`.

## Load the initial state

`GET /api/v1/sessions` requires a **Staff or Admin** JWT (`Staff` policy). It returns a
`PagedResponse<CartSummaryResponse>` (`items`, `totalCount`, `page`, `pageSize`) ordered with
**`open` sessions first**, then newest `startedAt` descending (tie-broken by `id`).
Supported optional query parameters:

- `status`: `open` | `closed` | `abandoned` (omit for all statuses; live dashboards typically pass `?status=open&pageSize=100` before merging SignalR `SessionUpdated` events).
- `cartId`: filter sessions for a specific cart (max 32 characters).
- `basketState`: `Verified` | `Pending` | `NeedsStaff` | `Auditing`.
- `page`: positive integer (default `1`).
- `pageSize`: integer from `1` to `100` (default `20`).

Session metadata, user names, active items, audit drafts, and pending movements are loaded with
EF Core `.AsSplitQuery()` to avoid Cartesian joins without per-session N+1 queries.

`GET /api/v1/sessions/{sessionId}` and `GET /api/v1/carts/{cartId}/session` both require a **Staff or Admin** JWT (`Staff` policy) and return
the same `CartSummaryResponse` for an individual session. `POST /api/v1/sessions`
and the hub start/close/join methods also use that session contract. Movement
acknowledgements keep their operation-result envelope, with the same full DTO
in `session` when present. Device credentials permit access to that cart only via `/hubs/cart`.

## HTTP endpoints (`/api/v1/sessions`)

| Method | Route | Policy | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/sessions` | `Staff` (`Staff` / `Admin`) | Paginated sessions (`?status=&cartId=&basketState=&page=1&pageSize=20`), `open` first then newest |
| `GET` | `/api/v1/sessions/{id}` | `Staff` (`Staff` / `Admin`) | Read one session summary with active items and audit state |
| `POST` | `/api/v1/sessions/{id}/close` | `Staff` (`Staff` / `Admin`) | Close or abandon an open session (`closedByUserId` is always derived from the authenticated JWT; `CloseReason.Paid` is rejected with `400` and reserved for completed payment settlement) |
| `POST` | `/api/v1/sessions/{sessionId}/staff-request` | `Staff` (`Staff` / `Admin`) | Freeze session for staff review (`NeedsStaff`) |
| `POST` | `/api/v1/sessions/{sessionId}/audit/start` | `Staff` (`Staff` / `Admin`) | Start a live staff recount draft (`Auditing`) |
| `POST` | `/api/v1/sessions/{sessionId}/audit/remove-item` | `Staff` (`Staff` / `Admin`) | Remove a mistaken scan from the active audit draft |
| `POST` | `/api/v1/sessions/{sessionId}/audit/commit` | `Staff` (`Staff` / `Admin`) | Commit the reviewed draft and restore `Verified` |
| `POST` | `/api/v1/sessions` | `Admin` | Manually start a session on a cart |
| `POST` | `/api/v1/sessions/{sessionId}/checkout` | `Admin` | Manually checkout a session |
| `POST` | `/api/v1/sessions/{sessionId}/movements` | `Admin` | HTTP equivalent of `ReportCartMovement` |
| `POST` | `/api/v1/sessions/{sessionId}/exit-confirmation` | `Admin` | HTTP equivalent of `ConfirmExitChoice` |

> Payment & session-claim routes under `/api/v1/sessions/{sessionId}/...` are documented in [payments.md](payments.md). Cart fleet and telemetry routes under `/api/v1/carts` are documented in [cart-fleet.md](cart-fleet.md).

Each session contains:

- `sessionId`, `cartId`, `userId`, `userName`, and `status`.
- `totalMinor`, `itemsCount`, `startedAt`, and `items`.
- `updatedAt`, `version`, `closedAt`, `closedByUserId`, and `closeReason`.
- `lastMovementSequence`, `basketWeightG`, `expectedBasketWeightG`, `pendingMovements`, `currentExitMovementId`, and `unconfirmedExitWeightG`.
- `pendingWeightG`, `basketState` (Verified=0, Pending=1, NeedsStaff=2, Auditing=3), `exitChoices`, `canCheckout`, `activePayment`, and `lastPayment`.
- `pendingWeightUncertaintyG`, `staffRequestedAt`, `staffRequestReason`, and nullable
  `audit` with the live recount list. Auditing=3 freezes normal accounting. See
  [staff recount and percentage tolerance](cart-staff-audit.md).

Pending is aggregate unknown mass, not a list/count of products. Exit choices contain
`sessionItemIds`, `invoiceWeightG`, and `pendingWeightG`; see the movement contract for
selection and mixed-exit cases. No clarification-item collection or special scan flow
is part of the session response. Both `canCheckout` and the server close/payment guards
enforce the exact same requirements, including verifying that `basketWeightG` falls
within the summed tolerance range of current `Inside` items once movements have reported
a scale reading.

`currentExitMovementId` is the FIFO head. `exitChoices` contains that question's
choices only; later exits remain in pendingMovements. `unconfirmedExitWeightG` on
the session sums all unallocated exits. The measured basket can therefore be lighter
than Inside invoice weight plus Pending while answers are outstanding. New entries
and scans still update the session; later exits settle in queue order. Show the head
question ahead of an instruction to remove unknown goods: Pending may still include
unknown contents already taken out but not yet allocated by an answer. Use measured
basketWeightG for the actual current scale reading. See the FIFO section in the
movement guide for history boundaries and automatic cascades.

`pendingWeightUncertaintyG` is uncertainty in the estimated unknown mass, derived
from recognized pieces' saved percentage allowances. For example, recognized 100g
at 3% plus an unknown entry, with total delta 300g, gives Pending=200g ±3g. It adds
no invoice charge and contains no extra fixed gram allowance. The UI can display
the approximate unknown mass; the server uses the margin in exit validation.

Each item contains its `id`, `variantId`, `productId`, `barcode`, Arabic and
English product names (`nameAr`, `nameEn`), nullable `imageUrl`, `unitPriceMinor`,
`expectedWeightG`, saved `weightTolerancePercent`, `source`, and `addedAt`. `source` uses the numeric CartItemSource
enum: Vision = 0, Scanner = 1, Manual = 2. Removed items are excluded. Each row
represents one added unit, matching the existing invoice model. The unit price
comes from the session item, preserving the price recorded when it was added.
Barcode, price and expected weight are now captured when adding a unit. Historical
rows may have null expected weight; migrations backfilled the stored barcode snapshot.
Names and images still come from the catalog. Full options/other variants are not
nested into invoice items. `basketPresence`, `removalRequestedAt`, movement counters
and full pending movement details are included; these fields require the movement migration.

The former `CartSessionResponseDto`, `LegacySessionItemDto`, and `/api/cart/*` routes
are removed. All session clients use string session statuses (`open`,
`closed`, `abandoned`), `nameAr`/`nameEn` instead of `productName`, and the unified
fields above. The former per-row `quantity` was always 1 and is no longer sent.
The existing start request with `cartId` and optional `userId` is retained.
Session reads that are not found use the application's standard not-found error.

After a successful movement save, the service reads the full summary once,
publishes that DTO through `SessionUpdated`, and returns it in the operation
acknowledgement. Exact receipt retries return the same contract for the
original session's current state without publishing another update. Closing
recalculates the total from active items' stored prices in the database, without
loading product display data for the calculation.

`version` is the persisted `LastActivityAt` UTC timestamp expressed as ticks in a
string (truncated to PostgreSQL microsecond precision and monotonically advanced on
every session mutation). This uses the existing timestamp and needs no database migration. Keep
versions per session and compare them with `BigInt` in JavaScript to preserve
precision. Ignore socket events whose version is older than or equal to the
stored version; repeated delivery should be safe. An HTTP snapshot can replace
an equal version, since it also refreshes current catalog labels.

## Subscribe to changes

Connect to `/hubs/cart` and listen for **`SessionUpdated`**. The payload is one
complete session DTO with all its active items, matching the HTTP response.

| Client | Subscribe | Receives |
| --- | --- | --- |
| Staff / Admin | `JoinSessionsGroup()` with a Staff/Admin JWT | Changes to every session. |
| Cart client | `JoinCartGroup(cartId, hardwareToken)` | Changes to that cart's sessions only. |

`LeaveSessionsGroup()` and `LeaveCartGroup(cartId)` unsubscribe. Anonymous users
and customers cannot join the all-sessions group (`Staff` policy allows `Staff` and `Admin`). Cart subscriptions
require the existing hardware credential to match the cart's configured token;
an unprovisioned cart cannot expose its session data without a token.

`JoinCartGroup` now returns the complete **open** session with its items, or
`null` when there is no open session. It subscribes before reading the snapshot.
Repeat this call after every reconnect; historical sessions are not returned by
this method. A connection belongs to one cart at a time. See
[cart-signalr.md](cart-signalr.md) for inbound device commands and retry rules.

Staff and admins receive `SessionUpdated` through `JoinSessionsGroup`, including when they
also join a cart for its separate alerts. The session staff/admin and cart update groups
have separate membership so these subscriptions do not duplicate a session
update. Group names for this routing are internal; clients use the hub methods.

## When an update is published

| Successful operation | Session update |
| --- | --- |
| `POST /api/v1/sessions` | Newly opened session with empty items. |
| `POST /api/v1/sessions/{sessionId}/movements` | Entire session after saving movement decisions. |
| `POST /api/v1/sessions/{sessionId}/close` | Entire closed or abandoned session. |
| `POST /api/v1/sessions/{sessionId}/checkout` | Same closed-session update through the existing close flow. |
| Hub `StartSession` | Newly opened session. |
| Hub `ReportCartMovement` | Entire session after every saved report, including pending evidence. Independent recognized items and the pending mass decision save atomically. |
| Hub `RemoveSessionItem`, `CancelItemRemoval` | Entire session after a change to removal intent. |
| Hub `ConfirmExitChoice` / HTTP exit-confirmation | Entire session after the saved customer choice. Exact retries publish nothing again. |
| Hub RequestStaff / Staff HTTP staff-request | Entire session with NeedsStaff and the saved help request. |
| Staff HTTP audit/start, remove-item, commit | Entire session with the latest audit draft/state or approved invoice. |
| Hub `CloseSession` | Entire closed session. |

The application service saves first, reads the committed session, then calls
the notification service. Closing publishes only after the whole session/cart
transaction commits. Validation failures and rolled-back writes publish no
`SessionUpdated` event. Uncertain movements are visible in pendingMovements; uncertainty alone
does not accuse the customer of fraud.

Physical item entry/exit, scan cancellation and removal intent use the movement
hub commands. No session-delete endpoint is provided. Direct SQL writes do not
generate application notifications.

## Initial load and reconnection

1. Register the `SessionUpdated` handler and connect.
2. Admins join `JoinSessionsGroup`; devices call `JoinCartGroup`.
3. Admins load the current sessions over HTTP. Devices use the snapshot returned
   by `JoinCartGroup`. Merge by `sessionId` and `version`, preserving any newer
   update received while the request was running. A `null` device snapshot means
   there is no active session; clear any previously displayed closed session.
4. On each event, replace only that session; add it if its ID is new. Apply the
   screen's active/closed filters using its updated status.
5. After reconnection, rejoin and repeat the appropriate synchronization above.

SignalR notifications are best effort. A failed send is logged after the save;
HTTP reads or the device join snapshot recover the state after missed updates. There is
no durable event replay or outbox in this change.

`SessionUpdated` is the only session state event for both staff/admins and carts.
The former `SessionStarted` and `SessionClosed` events are no longer sent; clients
must use `SessionUpdated` and read the session's `status` instead. Its payload always
includes all active items.
Cart fleet, telemetry, battery, and offline presence updates use the unified **`CartUpdated`**
event (`CartFleetItemResponse`), replacing any separate `LowBatteryWarning` event — see
[cart-fleet.md](cart-fleet.md). `CheckoutSuccess` remains separate. Uncertain weight
or identity is represented by the session review state; dedicated fraud events
remain deferred.
Catalog and dashboard-count SignalR updates are deferred.
