# Catalog API — Team Guide

All catalog endpoints run on .NET 10 + PostgreSQL under `/api/v1/...` (without a `/catalog` URL prefix or role prefixes).

## Access & Policies

| Surface | Policy / Access | Data Visibility |
| --- | --- | --- |
| Public `GET /api/v1/...` | `[AllowAnonymous]` (everyone) | Storefront read: active, available products and variants only |
| Managed `GET /api/v1/.../manage` | `Staff` (`Staff` + `Admin`) | Operational read: includes inactive products/variants and product counts |
| Mutations (`POST`, `PUT`, `PATCH`, `DELETE`) | `Admin` (`Admin` only) | Full catalog management |
| `/api/v1/dashboard/*` | `Staff` (`Staff` + `Admin`) | Operational summary counters |

Authorization is governed centrally by `AuthorizationPolicies.Staff` and `AuthorizationPolicies.Admin`. Login and JWT issuance live under `/api/v1/auth` — see [auth.md](auth.md).

---

## Categories

| Method | Endpoint | Policy |
| --- | --- | --- |
| `GET` | `/api/v1/categories` | Public |
| `GET` | `/api/v1/categories/{categoryId}` | Public |
| `GET` | `/api/v1/categories/manage` | `Staff` |
| `GET` | `/api/v1/categories/{categoryId}/manage` | `Staff` |
| `POST` | `/api/v1/categories` | `Admin` |
| `PUT`, `DELETE` | `/api/v1/categories/{categoryId}` | `Admin` |

Public reads return ID and both names; `/manage` adds `productCount`. Search and pagination are supported on both. Deleting a category that still holds any products (even inactive ones) returns `409 Conflict`; move products first. Details: [catalog-categories.md](catalog-categories.md).

---

## Products

| Method | Endpoint | Policy |
| --- | --- | --- |
| `GET` | `/api/v1/products` | Public |
| `GET` | `/api/v1/products/{productId}` | Public |
| `GET` | `/api/v1/products/manage` | `Staff` |
| `GET` | `/api/v1/products/{productId}/manage` | `Staff` |
| `POST` | `/api/v1/products` | `Admin` |
| `PUT` | `/api/v1/products/{productId}` | `Admin` |
| `PATCH` | `/api/v1/products/{productId}/status` | `Admin` |

Listings support name/barcode search, category filter, sorting, and pagination; `/manage` listings also support `isActive` filtering. A product is publicly visible only when active and backed by at least one active variant. Deactivating a product preserves historical invoice lines. Details: [catalog-products.md](catalog-products.md).

---

## Options & Values

Base: `/api/v1/products/{productId}/options`

| Method | Relative Endpoint | Policy |
| --- | --- | --- |
| `GET` | `/` (public) · `/manage` (operational) | Public / `Staff` |
| `GET` | `/{optionId}` (public) · `/{optionId}/manage` (operational) | Public / `Staff` |
| `POST` | `/` · `/with-values` | `Admin` |
| `PUT`, `DELETE` | `/{optionId}` | `Admin` |
| `GET` | `/{optionId}/values` (public) · `/{optionId}/values/manage` (operational) | Public / `Staff` |
| `GET` | `/{optionId}/values/{valueId}` (public) · `/{optionId}/values/{valueId}/manage` (operational) | Public / `Staff` |
| `POST` | `/{optionId}/values` | `Admin` |
| `PUT`, `DELETE` | `/{optionId}/values/{valueId}` | `Admin` |

Public reads expose only options and values used by active variants of an available product; `/manage` reads return all options and values. Deleting any option or value referenced by a variant (including inactive ones) returns `409 Conflict`. Deleting an unused option cascades to its values. Details: [catalog-options.md](catalog-options.md).

---

## Variants & Barcode Lookup

| Method | Public Endpoint | Managed Endpoint (`Staff`) |
| --- | --- | --- |
| `GET` | `/api/v1/variants` | `/api/v1/variants/manage` |
| `GET` | `/api/v1/variants/{variantId}` | `/api/v1/variants/{variantId}/manage` |
| `GET` | `/api/v1/variants/by-barcode/{barcode}` | `/api/v1/variants/by-barcode/{barcode}/manage` |
| `GET` | `/api/v1/variants/by-barcode?barcode=...` | `/api/v1/variants/by-barcode/manage?barcode=...` |
| `GET` | `/api/v1/products/{productId}/variants` | `/api/v1/products/{productId}/variants/manage` |

Use the query-string barcode form with URL encoding when barcodes contain characters such as `/`.

| Method | Write Endpoint | Policy |
| --- | --- | --- |
| `POST` | `/api/v1/products/{productId}/variants` | `Admin` |
| `PUT` | `/api/v1/products/{productId}/variants/{variantId}` | `Admin` |
| `PATCH` | `/api/v1/products/{productId}/variants/{variantId}/status` | `Admin` |

Barcodes are globally unique across the catalog, including inactive variants. Prices are stored in minor currency units (piasters) and weights in grams. Option value associations are submitted inside variant `POST`/`PUT` (`optionValueIds`, at most one value per option from the same product; empty list allowed) and saved atomically. Details: [catalog-variants.md](catalog-variants.md).

---

## Product Images & Dashboard

| Method | Endpoint | Policy | Purpose |
| --- | --- | --- | --- |
| `POST` | `/api/v1/products/{productId}/image` | `Admin` | Upload or replace product image (`multipart/form-data`, field `file`, max 5 MiB) |
| `DELETE` | `/api/v1/products/{productId}/image` | `Admin` | Remove product image (`204`) |
| `GET` | `/api/v1/product-images/{fileName}` | Public | Read locally stored product image |
| `GET` | `/api/v1/dashboard/summary` | `Staff` | Complete catalog counters |
| `GET` | `/api/v1/dashboard/products/summary` | `Staff` | Product-only counters |
| `GET` | `/api/v1/dashboard/shelves/summary` | `Staff` | Smart shelf counters |
| `GET` | `/api/v1/dashboard/carts/summary` | `Staff` | Smart cart fleet counters |

Details: [catalog-images.md](catalog-images.md) · [catalog-dashboard.md](catalog-dashboard.md).

---

## Local Run & Verification

From the repository root:

```powershell
dotnet restore backend/SARE.sln
dotnet ef database update --project backend/SARE.Infrastructure --startup-project backend/SARE.Api
dotnet run --project backend/SARE.Api
dotnet test backend/SARE.sln
```

- Configure `ConnectionStrings:Database` (User Secrets or `ConnectionStrings__Database`) for PostgreSQL and `Jwt:*` settings for JWT signing/validation.
- Configure `ProductImages:StoragePath` (`ProductImages__StoragePath`) to a persistent writable directory and back it up alongside PostgreSQL.
- Ready-to-run HTTP examples are in [SARE.Api.http](../SARE.Api/SARE.Api.http).
- **Conventions & Status Codes:** `POST` returns `201 Created` + `Location` (image upload returns `200`); `PUT`/`PATCH` return `200 OK`; `DELETE` returns `204 No Content`. Errors use Problem Details: `400` validation, `401` unauthenticated, `403` forbidden, `404` not found, `409` conflict/concurrency, `413` payload too large.
- **Optimistic Concurrency:** Any edit to a product or its children updates `updatedAt` (used as an optimistic concurrency token). Concurrent edits during request execution return `409 Conflict` and roll back the entire operation cleanly.
