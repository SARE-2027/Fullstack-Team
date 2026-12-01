# Authentication & Authorization Policies

All authentication endpoints live under `/api/v1/auth` in `AuthController`. SARE uses **ASP.NET Core Identity + JWT Bearer** authentication with single-use rotating refresh tokens.

---

## 1. Endpoints (`/api/v1/auth`)

| Method | Route | Access | Status Codes | Description |
| --- | --- | --- | --- | --- |
| `POST` | `/api/v1/auth/register` | Public | `200`, `400` | Register a new `Customer` account and issue JWT + refresh token |
| `POST` | `/api/v1/auth/login` | Public | `200`, `400`, `401` | Authenticate with email and password |
| `POST` | `/api/v1/auth/login-nfc` | Public | `200`, `400`, `401` | Authenticate using a registered NFC card (`nfcUid`) |
| `POST` | `/api/v1/auth/refresh` | Public | `200`, `400`, `401` | Rotate refresh token and issue a fresh JWT + refresh token pair |
| `POST` | `/api/v1/auth/revoke` | Authenticated | `204`, `401` | Revoke one of the current user's refresh tokens |
| `GET` | `/api/v1/auth/me` | Authenticated | `200`, `401`, `404` | Return the authenticated user's profile (`UserDto`) |

### Validation & Runtime Behavior

- **`POST /api/v1/auth/register`**:
  - `name`: required, trimmed, max 100 characters.
  - `email`: required, valid email format, max 256 characters, trimmed and lowercased; duplicate emails return `400`.
  - `password`: required, minimum 6 characters (plus Identity password rules).
  - `nfcUid`: optional, trimmed, max 64 characters; blank becomes `null`; duplicate NFC UID returns `400`.
  - Assigns the `Customer` role automatically and sets `isActive = true`.
- **`POST /api/v1/auth/login`**:
  - Rejects unknown emails, inactive users (`isActive == false`), and wrong passwords with `401 Unauthorized` (`"Invalid credentials."`).
  - Tracks failed password attempts via ASP.NET Core Identity lockout: **5 consecutive failures lock the account for 5 minutes** (`401 Unauthorized`), and a valid login resets the failure counter.
- **`POST /api/v1/auth/login-nfc`**:
  - `nfcUid`: required, trimmed, max 64 characters. Rejects unknown NFC UIDs, inactive users, and locked-out accounts with `401 Unauthorized`.
  - **Restricted to `Customer` accounts:** `Staff` and `Admin` accounts cannot log in via NFC alone (`401 Unauthorized`).
- **`POST /api/v1/auth/refresh`**:
  - Validates the signing key, issuer, and audience of `accessToken` while ignoring expiration (`ValidateLifetime = false`). Malformed or invalid-signature access tokens return `401 Unauthorized`.
  - Refresh tokens are persisted as **SHA-256 hashes** only (never plaintext) and consumed via an **atomic conditional SQL update** (`revoked_at_utc IS NULL AND expires_at_utc > now`) so concurrent refresh races can succeed at most once.
  - Verifies the user still exists and is active, then issues a new token pair. Replaying an already-used refresh token returns `401 Unauthorized`.
- **`POST /api/v1/auth/revoke`**:
  - Request body is a raw JSON string (`"<refresh-token>"`).
  - Only revokes tokens owned by the authenticated user (`userId` from JWT); attempting to revoke another user's token or an already-revoked token is a no-op returning `204 No Content`.
- **`GET /api/v1/auth/me`**:
  - Reads `userId` from the authenticated JWT and returns `UserDto` (or `404` if the user no longer exists).
- **Unified Error Format (RFC 7807 `ProblemDetails`)**:
  - All validation (`400`), authentication (`401`), and lookup (`404`) errors flow through `GlobalExceptionHandler` and return `application/problem+json` with `status`, `title`, `detail` (or `errors` for FluentValidation), `instance`, `traceId`, and structured `errorCode` values (e.g., `EMAIL_ALREADY_EXISTS`, `NFC_UID_ALREADY_EXISTS`, `INVALID_CREDENTIALS`, `ACCOUNT_LOCKED`, `NFC_LOGIN_FORBIDDEN`, `INVALID_ACCESS_TOKEN`, `INVALID_REFRESH_TOKEN`, `USER_NOT_FOUND`).

### Request & Response Examples

#### `POST /api/v1/auth/register`
```json
{
  "name": "Ahmed Ali",
  "email": "ahmed@example.com",
  "password": "Password123!",
  "nfcUid": "NFC-123"
}
```

#### `POST /api/v1/auth/login`
```json
{
  "email": "admin@sare.com",
  "password": "Admin@123456"
}
```

#### `POST /api/v1/auth/login-nfc`
```json
{
  "nfcUid": "NFC-123"
}
```

#### `POST /api/v1/auth/refresh`
```json
{
  "accessToken": "<current-or-expired-jwt>",
  "refreshToken": "<active-refresh-token>"
}
```

#### `AuthResponse` (`register`, `login`, `login-nfc`, `refresh`)
```json
{
  "id": "82cd1b5f-ea3b-4d94-91a2-83a11e735ab1",
  "name": "Ahmed Ali",
  "email": "ahmed@example.com",
  "roles": ["Customer"],
  "accessToken": "<jwt-bearer-token>",
  "refreshToken": "<refresh-token>",
  "expiresAtUtc": "2026-12-01T06:30:00Z"
}
```

#### `UserDto` (`GET /api/v1/auth/me`)
```json
{
  "id": "82cd1b5f-ea3b-4d94-91a2-83a11e735ab1",
  "name": "Ahmed Ali",
  "email": "ahmed@example.com",
  "nfcUid": "NFC-123",
  "isActive": true,
  "roles": ["Customer"],
  "createdAt": "2026-12-01T05:00:00Z"
}
```

---

## 2. Identity Roles

`UserRoles` defines three built-in roles:

- **`Customer`**: Store shoppers (mobile app, public catalog browsing, claiming/paying own sessions, personal wallet).
- **`Staff`**: Store floor operators and cashiers (all operational reads, live dashboards, cart fleet status, session monitoring/closure/audits, smart shelf operations, cashier payment queue, customer wallet top-ups).
- **`Admin`**: Store administrators (inherits everything `Staff` can do, plus catalog mutations, hardware provisioning, payment method configuration, payment dispute resolution, and manual session/movement endpoints).

---

## 3. Unified Authorization Policies (`AuthorizationPolicies`)

Instead of overlapping feature-specific policy names, the API uses **two hierarchical role policies** alongside `[Authorize]` and `[AllowAnonymous]`:

| Level | Attribute | Allowed Callers | Covered Surfaces |
| --- | --- | --- | --- |
| **Public / Custom Token** | `[AllowAnonymous]` | Anyone (or hardware/webhook secret) | Public storefront reads (`/api/v1/categories`, `/products`, `/variants`, `/product-images`, `/payment-methods`), public auth endpoints, hardware telemetry (`X-Cart-Token` / `X-Shelf-Token`), payment webhooks (`X-Transfer-Secret` / signature), and dev mock endpoints |
| **Authenticated User** | `[Authorize]` | `Customer`, `Staff`, `Admin` *(with resource ownership checks)* | `/api/v1/auth/me`, `/api/v1/auth/revoke`, `/api/v1/wallets/me*`, session claim, session payment initiation/proof/cancel/receipt |
| **Operational (`Staff`)** | `[Authorize(Policy = AuthorizationPolicies.Staff)]` | `Staff`, `Admin` | All `/api/v1/dashboard/*` summaries, all catalog `/manage` reads (categories, products, options, variants), cart fleet read/status/active-session, session reads/close/staff-request/audit (`start`, `remove-item`, `commit`), shelf reads/status/reconcile/movements/resolve, cashier queue (`pending`, `by-reference`, `confirm`, `reject`), customer wallet lookup/top-up, and live SignalR dashboard subscriptions (`JoinSessionsGroup`, `JoinCashierQueueGroup`, `JoinShelvesGroup`) |
| **Administrative (`Admin`)** | `[Authorize(Policy = AuthorizationPolicies.Admin)]` | `Admin` only | All catalog mutations (`POST/PUT/PATCH/DELETE` on categories, products, images, options, values, variants), hardware provisioning & token rotation (`POST /api/v1/carts`, `POST /api/v1/carts/{id}/rotate-token`, `POST /api/v1/shelves`, `POST /api/v1/shelves/{id}/rotate-token`, `PUT /api/v1/shelves/{id}/variant`, `Set/GetCartRegistrationOpen`, `Set/GetShelfRegistrationOpen`), payment method administration (`/api/v1/payment-methods/manage`, `GET {code}`, `POST`, `PUT`, `PATCH`), payment dispute resolution (`needs-review`, `resolve-review`), and manual session operations (`POST /api/v1/sessions`, `checkout`, `movements`, `exit-confirmation`) |

- Missing, invalid, or expired JWT returns `401 Unauthorized`.
- Valid JWT without the required role returns `403 Forbidden`.

---

## 4. Credential Transport & Configuration

- **HTTP APIs:** `Authorization: Bearer <accessToken>`
- **SignalR Hubs (`/hubs/cart`, `/hubs/shelf`):** Reads JWT from `Authorization` header or `?access_token=<jwt>` query string (automatically wired by SignalR client `accessTokenFactory`).
- **Hardware Devices (no JWT):**
  - Carts: `X-Cart-Token: <hardwareToken>` header on `PATCH /api/v1/carts/{cartId}/telemetry`, or `JoinCartGroup(cartId, hardwareToken)` on `/hubs/cart`.
  - Shelves: `X-Shelf-Token: <hardwareToken>` header on `PATCH /api/v1/shelves/{shelfId}/telemetry`, or `JoinShelfGroup(shelfId, hardwareToken)` on `/hubs/shelf`.
- **Configuration (`Jwt`, `RateLimiting`, `Cors`, `ForwardedHeaders` sections in `appsettings.json` / User Secrets / env vars):**
  - `Jwt:SecretKey` (required signing secret; **in `Production`, startup fails fast** if missing, shorter than 32 bytes, or still set to the default development key)
  - `Jwt:Issuer` / `Jwt:Audience`
  - `Jwt:ExpiryMinutes` (default: `60`)
  - `Jwt:RefreshTokenExpiryDays` (default: `7`)
  - `RateLimiting:AuthEndpointsPermitLimit` (default: `20` per IP per `RateLimiting:WindowSeconds` on `register`, `login`, `login-nfc`, `refresh`; `0` disables)
  - `ForwardedHeaders:Enabled` (set `true` behind a reverse proxy so IP rate limiting uses `X-Forwarded-For`)
  - `Cors:AllowedOrigins` (explicit origin allow-list; empty allows local origins in `Development`/`Testing` and denies cross-origin requests in `Production`)
