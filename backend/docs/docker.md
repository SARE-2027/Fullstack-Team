# Running SARE Backend & PostgreSQL with Docker

This guide covers the fastest way to spin up the SARE API and PostgreSQL for every team member (frontend, hardware, and backend) with a single command.

---

## 1. Frontend & Hardware Teams (No .NET SDK, PostgreSQL, or Local Build)

Install **Docker Desktop** only, then run `docker-compose.prebuilt.yml` to pull the prebuilt multi-arch image from GitHub Container Registry (`ghcr.io` — supports Windows/Linux x64, Mac Apple Silicon, and Raspberry Pi ARM64):

```powershell
# From the repository root (or even with docker-compose.prebuilt.yml alone)
docker compose -f docker-compose.prebuilt.yml pull
docker compose -f docker-compose.prebuilt.yml up -d
```

Within seconds:
- PostgreSQL 16 starts and applies all **EF Core migrations** automatically.
- The default admin (`admin@sare.com` / `Admin@123456`), demo products, and 7 built-in payment methods are seeded automatically.
- **API & Swagger UI:** `http://localhost:5000/swagger`
- **Health Check:** `http://localhost:5000/health` *(verifies live PostgreSQL connectivity; returns `200` when connected or `503` when unreachable)*
- **Kiosk App (`sare_kiosk.exe`):** Connects directly to `http://localhost:5000` with zero extra configuration.

> **Production Deployment Note:** When running with `ASPNETCORE_ENVIRONMENT=Production`, you must override `Jwt__SecretKey` (>= 32 chars), `Payments__TransferInboxSecret`, and `Cors__AllowedOrigins__0` via environment variables; startup intentionally fails fast if default development secrets are still configured.

> **First-time repository owner note for `ghcr.io`:**
> After the first run of the `Publish SARE Backend Docker Image` GitHub Action, open **Packages -> `sare-api` -> Package settings** on GitHub and set visibility to **Public** (or link it to the repository) so teammates can pull the image without running `docker login ghcr.io`.

---

## 2. Backend Team (Build & Run from Local Source)

```powershell
# Build and start local API + PostgreSQL
docker compose up --build -d

# Follow API logs
docker compose logs -f api

# Also start pgAdmin (http://localhost:5050)
docker compose --profile tools up -d

# Stop containers while preserving database data
docker compose down

# Stop containers and wipe database volumes + uploaded images for a clean reset
docker compose down -v
```

To customize ports, passwords, or secrets, copy `.env.example` to `.env` and edit the values.

---

## 3. Connecting an Admin Web Frontend Later

When adding an admin web dashboard under `frontend/sare_admin` with a `Dockerfile`, uncomment the `admin-web` service in `docker-compose.yml` to launch it alongside `api` and `db` with `docker compose up -d`.
