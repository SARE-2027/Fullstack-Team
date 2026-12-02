# Smart Cart Provisioning & Registration

## 1. First-Time Hardware Self-Provisioning (SignalR)

All cart devices run the same firmware image. Each cart's identity is persisted in a local configuration file on its SD card rather than hardcoded or kept only in memory.

1. On startup, the device reads `cartId` and `hardwareToken` from its persistent local file.
2. If the device has not been provisioned yet (no saved credentials), it connects to `/hubs/cart` and invokes `RegisterCart({})` or `RegisterCart({ "swVersion": "pi-v1" })`.
3. The server creates a new cart and returns `CartRegistrationResponse`. The device **must atomically persist both `cartId` and the raw `hardwareToken`** before continuing (never store a hash instead of the raw token).
4. After saving, the device invokes `JoinCartGroup(cartId, hardwareToken)` using the persisted credentials.
5. On every subsequent boot or reconnect, the device loads the saved credentials and invokes `JoinCartGroup` only — never `RegisterCart` again.

### Registration Gate Security

- `RegisterCart` is `[AllowAnonymous]` but **closed by default**.
- An `Admin` opens registration during physical onboarding via `SetCartRegistrationOpen(true)` on `/hubs/cart`, provisions the carts, and closes it via `SetCartRegistrationOpen(false)` (current state can be read with `GetCartRegistrationOpen()`).
- While closed, `RegisterCart` fails with `REGISTRATION_CLOSED` without writing to the database.
- The gate state is backed by `IDistributedCache` (`CartRegistrationGate`, key `sare:cart:registration-open`), which runs in-memory locally (resetting to closed on restart) and shares state across instances when backed by Redis. Opening the gate sets an automatic `15`-minute absolute expiration (`DefaultOpenDuration`) so an abandoned onboarding window closes automatically; calling `SetCartRegistrationOpen(true)` again refreshes the window. Closing registration only blocks new provisioning; already-registered carts continue calling `JoinCartGroup` normally.
- `RegisterCart` does not join any groups, does not start a session, and never broadcasts the raw `hardwareToken` to other subscribers (only `CartUpdated` without the token is broadcast to dashboard listeners).

### Device Boot Example

```javascript
connection.on("SessionUpdated", session => {
  // Display the session and its items; merge using sessionId and version.
});
await connection.start();

let credentials = await loadDeviceCredentials();
if (credentials === null) {
  const registration = await connection.invoke("RegisterCart", { swVersion: "pi-v1" });
  credentials = {
    cartId: registration.cartId,
    hardwareToken: registration.hardwareToken
  };
  await saveDeviceCredentialsAtomically(credentials);
}

const session = await connection.invoke(
  "JoinCartGroup", credentials.cartId, credentials.hardwareToken);
```

- `loadDeviceCredentials` must return `null` only for an unprovisioned device. If the file is corrupted, saving fails, or `JoinCartGroup` rejects the token, surface a provisioning error instead of wiping credentials or auto-re-registering.
- Hub error codes: `REGISTRATION_CLOSED`, `VALIDATION_FAILED`, `CART_ALREADY_JOINED` (if the connection is already bound to a cart).

---

## 2. Manual Provisioning via HTTP (`Admin`)

`POST /api/v1/carts` requires an `Admin` JWT (`AuthorizationPolicies.Admin`). Unauthenticated requests return `401`; `Customer` and `Staff` return `403`.

Send a JSON body (`{}` is valid; `swVersion` is optional, trimmed, max 32 characters; blank becomes `null`, longer values return `400`):

```json
{
  "swVersion": "cart-v1"
}
```

Both the HTTP endpoint and SignalR `RegisterCart` call `ICartService.RegisterCartAsync`. HTTP returns `201 Created` with `Cache-Control: no-store`:

```json
{
  "cartId": "e4617fac59cf4be0b3bc745cb5de95ae",
  "hardwareToken": "<device-secret-returned-once>",
  "status": "active",
  "swVersion": "cart-v1"
}
```

### Credential & Lifecycle Guarantees

- The server generates a 32-character hex `cartId` (`Guid.NewGuid().ToString("N")`) and an independent 256-bit random `hardwareToken` (64 lowercase hex characters).
- Only the SHA-256 hash is persisted in `TokenHash`; the hash is never returned in responses, and the raw token is shown **once** at creation time.
- Never log `CartRegistrationResponse` or embed a cart's hardware token in customer apps or shared frontend bundles.
- Newly created carts start with `status = "active"`, `lastSeenAt = null`, and `batteryPct = null` (`isOnline = false` until the device sends its first telemetry report).
- Registration is not idempotent: calling it twice creates two distinct carts. Do not blindly retry on an unknown network outcome.

---

## 3. Connecting & Managing Fleet Carts

After manual provisioning, configure the device with the server URL, `cartId`, and `hardwareToken`, then invoke `JoinCartGroup(cartId, hardwareToken)` on `/hubs/cart`. A `null` return means the cart joined cleanly with no open session and is ready for `StartSession`.

- **Fleet management, status toggling, HTTP telemetry, battery rules, `CartUpdated`, and offline presence:** [cart-fleet.md](cart-fleet.md)
- **Full `/hubs/cart` device and dashboard command contract:** [cart-signalr.md](cart-signalr.md)
- **Session HTTP reads and live updates:** [session-realtime.md](session-realtime.md)
