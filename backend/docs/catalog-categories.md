# Catalog categories API

Base route: `/api/v1/categories`.

The managed read endpoints (`/manage`) require the `Staff` policy (`Staff` or `Admin` role); write endpoints (`POST`/`PUT`/`DELETE`) require the `Admin` policy (`Admin` role). Login and token issuance are available under `/api/v1/auth`.

Users and guests can read categories through `GET /api/v1/categories` and `GET /api/v1/categories/{categoryId}`, without a token. All categories are readable, including empty categories, since the category model has no visibility/status field. Administrative product counts are returned by the `/manage` read routes.

## Management endpoints

| Method | Route | Policy | Success | Behavior |
| --- | --- | --- | --- | --- |
| GET | `/manage` | `Staff` (`Staff` / `Admin`) | `200` | Search, pagination, and product count per category. |
| GET | `/{categoryId}/manage` | `Staff` (`Staff` / `Admin`) | `200` | Category details with product count. |
| POST | `/` | `Admin` | `201` | Create a category; response includes a `Location` header pointing to `/{categoryId}/manage`. |
| PUT | `/{categoryId}` | `Admin` | `200` | Replace both category names. |
| DELETE | `/{categoryId}` | `Admin` | `204` | Delete only when there are no products in the category. |

## User endpoints

| Method | Full route | Success | Behavior |
| --- | --- | --- | --- |
| GET | `/api/v1/categories` | `200` | Search and pagination; category ID and both names. |
| GET | `/api/v1/categories/{categoryId}` | `200` | Category ID and both names. |

User requests use the same search and pagination parameters as management requests. Unauthenticated POST, PUT, and DELETE return `401`; non-admin writes return `403`.

`categoryId` is a GUID. An absent category returns `404`; an invalid GUID in the route does not match the endpoint and also returns `404`.

## Requests and responses

POST and PUT accept the same body:

```json
{
  "nameAr": "مشروبات",
  "nameEn": "Drinks"
}
```

Both names are required, trimmed before validation/storage, and limited to 100 characters after trimming. Duplicate names are allowed by the current schema; no uniqueness rule has been added.

An individual response:

```json
{
  "id": "82cd1b5f-ea3b-4d94-91a2-83a11e735ab1",
  "nameAr": "مشروبات",
  "nameEn": "Drinks",
  "productCount": 3
}
```

List query parameters:

| Parameter | Default | Rules |
| --- | --- | --- |
| `search` | none | Trimmed substring search over both names, ignoring letter case. Maximum 100 characters. `%` and `_` are treated as literal search text. |
| `page` | `1` | Positive integer; offsets outside the supported integer range are rejected. |
| `pageSize` | `20` | Integer from 1 to 100. |

Example: `GET /api/v1/categories/manage?search=drinks&page=1&pageSize=20`.

```json
{
  "items": [],
  "totalCount": 0,
  "page": 1,
  "pageSize": 20
}
```

Results are ordered by English name and then ID for stable pagination. `totalCount` counts categories matching the search before pagination. `productCount` includes active and inactive products and is computed in the database without loading the products into memory. An empty result or a page after the last page returns `200` with an empty `items` array.

## Errors and deletion

Errors use Problem Details (`application/problem+json`); validation errors include an `errors` dictionary with camelCase field names.

- `400`: Invalid names, query parameters, or JSON body.
- `401`: Missing, invalid, or expired token.
- `403`: Authenticated user without the `admin` role.
- `404`: Category does not exist.
- `409`: Category contains any products, including inactive products. Move them to a different category first.

The application checks for products before deletion. PostgreSQL's existing restricted foreign key also prevents a concurrent product insertion from allowing an invalid deletion; that specific constraint violation is translated to `409`. Concurrent deletion of the same category is translated to `404`. No schema changes or new migrations are required for this feature.

## Local development

Apply the existing migration to your configured PostgreSQL database if necessary, then run the API:

```powershell
dotnet ef database update --project backend/SARE.Infrastructure --startup-project backend/SARE.Api
dotnet run --project backend/SARE.Api --launch-profile http
```

In Development, the initializer creates roles and the configured default admin. Log in using `DefaultAdmin:Email` and `DefaultAdmin:Password` from your local configuration:

```http
POST /api/v1/auth/login
Content-Type: application/json

{ "email": "your-admin-email", "password": "your-local-admin-password" }
```

Send the returned `accessToken` as `Authorization: Bearer <token>`. JWT generation and validation share `Jwt:SecretKey`, `Jwt:Issuer`, and `Jwt:Audience`. Keep local overrides in User Secrets. The earlier `dotnet user-jwts` setup does not automatically share the integrated authentication feature's signing key.

See [integration notes](integration-startup.md) before applying migrations to a database created from an older branch.

Request examples are available in `SARE.Api/SARE.Api.http`.

## Verification

```powershell
dotnet test backend/SARE.sln
```

The API integration tests exercise real HTTP routing, validation, the application service, repository queries, persistence, and signed JWT authentication. Each test uses a separate SQLite database. The PostgreSQL foreign-key race is simulated by injecting the provider exception; running these tests does not require or modify a PostgreSQL database.
