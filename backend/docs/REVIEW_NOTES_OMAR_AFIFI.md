# Backend Hardening & Kiosk Contract Suggestions — Review Notes (Omar Afifi)

> **To the Backend Team:**
> While auditing and aligning the Flutter Kiosk (`frontend/sare_kiosk`) against the latest `/api/v1` and `/hubs/cart` backend updates, I spotted a few security, concurrency, and cross-stack contract edge cases and implemented tested fixes on a dedicated branch (`refactor/backend-hardening-suggestions`), merged into `main` as an isolated merge commit (`09f1009`).
>
> - **Isolated & Easily Reviewable:** All backend changes are grouped cleanly in commit `7872d4a` / merge `09f1009`, completely separate from the Flutter Kiosk merge (`e432086`).
> - **No breaking DTO, route, or SignalR signature changes were introduced** — the Flutter Kiosk works cleanly even if any backend item is adjusted or reverted (`git revert -m 1 09f1009`).
> - Please review at your convenience: feel free to keep as-is, adjust anything to match your planned backend direction, or remove any piece you don't want.
> - You can delete this `REVIEW_NOTES_OMAR_AFIFI.md` file once reviewed.

---

## Summary of Proposed Changes

### 1. Security, Device Auth & Rate-Limiting Hardening
- **Uniform Cart/Shelf Authentication & Anti-Enumeration (`CartHub.cs`, `ShelfHub.cs`, `CartService.cs`):**
  - Standardized missing/invalid cart credential errors in `CartHub.JoinCartGroup` (`INVALID_CART_TOKEN`) and guarded `LeaveCartGroup` against empty IDs.
  - Stored the verified `TokenHash` in `Context.Items` instead of the raw hardware token and compared hashes with `CryptographicOperations.FixedTimeEquals`.
  - Tracked `SessionAdminsJoined` per connection so staff joining both `SessionAdmins` and a cart group do not receive duplicate `SessionUpdated` / `CartUpdated` events, and restored cart-group membership cleanly on `LeaveSessionsGroup`.
  - Normalized `SwVersion` in `CartService` and added `UpdateAuthenticatedTelemetryAsync` for already-authenticated hub connections.
- **RFC 7807 Consistency on Auth Endpoints (`AuthController.cs`, `AuthService.cs`, `AuthException.cs`):**
  - Routed auth errors cleanly through domain exceptions / RFC 7807 `ProblemDetails`, trimmed `NfcUid` before uniqueness checks, and tightened token-revoke validation.
- **Configurable Rate Limiting & Production Guards (`RateLimitingOptions.cs`, `ServiceCollectionExtensions.cs`, `ApplicationBuilderExtensions.cs`, `Program.cs`, `CartsController.cs`, `PaymentsController.cs`):**
  - Added configurable rate-limiting policies (`CartHardwareTelemetry`, `ShelfHardwareTelemetry`, `AuthEndpoints`, `PaymentWebhooks`).
  - Strengthened production CORS and JWT secret configuration validation.

### 2. Payment Batch-Expiration Concurrency Fix & Atomic Auto-Cancel
- **Preserved Concurrency Tokens in Batch-Expiry Fallback (`PaymentRepository.cs`):**
  - Fixed a concurrency edge case in `GetCashierPendingQueueAsync` batch expiration: if a batch `SaveChangesAsync()` conflicts, the per-transaction fallback (`TryUpdateTransactionsAsync` -> `TryUpdateTransactionAsync`) now uses `_preservedOriginalValues` / `AttachWithPreservedOriginals` so `OriginalValues[UpdatedAtUtc]` and PostgreSQL `Version` (`xmin`) are preserved and concurrently settled payments on the same timestamp tick are never overwritten.
- **Transactional Payment Auto-Cancel & Receipt Guards (`PaymentService.cs`, `PaymentService.Settlement.cs`, `WalletService.cs`, `CartMovementService.cs`, `CartMovementProcessor.cs`, `CartMovementService.Audit.cs`, `SessionService.cs`, `SessionRepository.cs`):**
  - Ensured pending payments are cancelled atomically within the same `DbContext` transaction on basket mutations (surviving concurrent idempotency replays) and hardened receipt ownership/status edge cases.

### 3. Deterministic Time (`TimeProvider`) & Config-Gated Dev Seeding
- **Clock Injection (`JwtTokenGenerator.cs`, `CartNotificationService.cs`, `PaymentService.Settlement.cs`):**
  - Injected `TimeProvider` for deterministic timestamp generation and testability.
- **Config-Gated Demo Seeding (`DbInitializer.cs`, `appsettings.json`, `appsettings.Development.json`, `UserRepository.cs`):**
  - Gated demo seed data cleanly behind `Database:SeedDemoData` and `DefaultCart:HardwareToken` in `appsettings.Development.json` (seeding both `CART_01` and `CART-01` with the configured dev token, 7 demo catalog products, and 3 NFC demo customers with wallets in development only, without polluting production).

### 4. Security Advisory Fix (`NU1903`)
- **`.csproj` Package Patch (`SARE.Api.csproj`, `SARE.Domain.csproj`, `SARE.Infrastructure.csproj`, `SARE.Api.Tests.csproj`):**
  - Upgraded `.NET 10` package references to `10.0.15`, eliminating the NuGet `NU1903` vulnerability warning and bringing `dotnet build` to **0 errors, 0 warnings**.

### 5. New Automated Test Suites (+15 Tests)
- `SARE.Api.Tests/BackendHardeningTests.cs` (**9 tests**): RFC 7807 auth errors, `CartHub` uniform join & anti-duplicate broadcasts, rate limiting, telemetry auth, `DbInitializer` seeding, production JWT/CORS validation, receipt edge cases, and atomic payment auto-cancel.
- `SARE.Api.Tests/BatchExpirationConcurrencyRegressionTests.cs` (**3 tests**): Regression coverage verifying fallback expiration handles concurrency conflicts without overwriting concurrently settled same-tick payments.
- `SARE.Api.Tests/KioskCrossStackContractTests.cs` (**3 tests**): Black-box wire JSON contract tests validating `CartHub` lifecycle, public kiosk HTTP shapes, and scan-only (`isScaleReady == false`) checkout flow against the Flutter Kiosk expectations.

---

## Verification Executed Before Pushing

| Check | Command | Result |
| :--- | :--- | :--- |
| **Build** | `dotnet build backend/SARE.sln --no-restore -p:UseSharedCompilation=false` | **0 Errors, 0 Warnings** (`NU1903` resolved) |
| **Full Test Suite** | `dotnet test backend/SARE.sln --no-restore` | **425 / 425 Passed** (`0` failed, `0` skipped across `26` test classes) |

---

## Reviewer Checklist
- [ ] Review `CartHub.cs` / `ShelfHub.cs` error codes (`INVALID_CART_TOKEN`) and group-membership logic.
- [ ] Review `PaymentRepository.cs` concurrency fallback (`_preservedOriginalValues`).
- [ ] Review `DbInitializer.cs` & `appsettings.Development.json` (`Database:SeedDemoData`, `DefaultCart:HardwareToken`).
- [ ] Review `RateLimitingOptions.cs` defaults for telemetry/auth/webhook traffic.
- [ ] Delete `backend/docs/REVIEW_NOTES_OMAR_AFIFI.md` once review is complete (optional).
