# Dashboard summaries (`/api/v1/dashboard`)

All endpoints in `DashboardController` require a signed JWT matching the **`Staff`** policy (`Staff` or `Admin` role). Anonymous requests return `401`; `Customer` requests return `403`.

| Method | Route | Policy | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/dashboard/summary` | `Staff` (`Staff` / `Admin`) | Complete catalog counters (categories, products, variants, options) |
| `GET` | `/api/v1/dashboard/products/summary` | `Staff` (`Staff` / `Admin`) | Product-only counters |
| `GET` | `/api/v1/dashboard/shelves/summary` | `Staff` (`Staff` / `Admin`) | Smart shelf fleet, stock, battery, and anomaly counters |
| `GET` | `/api/v1/dashboard/carts/summary` | `Staff` (`Staff` / `Admin`) | Smart cart fleet, online/offline, active session, and battery counters |

## Catalog summary (`GET /api/v1/dashboard/summary`)

```json
{
  "totalCategories": 2,
  "totalProducts": 3,
  "activeProducts": 2,
  "inactiveProducts": 1,
  "availableProducts": 1,
  "productsWithoutActiveVariants": 1,
  "totalVariants": 3,
  "activeVariants": 2,
  "inactiveVariants": 1,
  "availableVariants": 1,
  "totalOptions": 1,
  "totalOptionValues": 2
}
```

Active/inactive counters refer to each row's own status flag. Available variants require both the variant and its product to be active. Available products require an active product and at least one active variant. `productsWithoutActiveVariants` includes all products, regardless of their status. Categories include empty categories, and option/value counts include unused options/values and inactive parents. All catalog counters are computed in one SQL statement to share a database snapshot; an empty catalog returns all zeros.

## Shelves summary (`GET /api/v1/dashboard/shelves/summary`)

```json
{
  "totalShelves": 12,
  "activeShelves": 10,
  "disabledShelves": 1,
  "restockingShelves": 1,
  "onlineShelves": 9,
  "offlineShelves": 3,
  "lowStockShelves": 2,
  "lowBatteryShelves": 1,
  "pendingPickupUnits": 4,
  "overduePickupUnits": 1,
  "openAttentionMovements": 1
}
```

## Carts summary (`GET /api/v1/dashboard/carts/summary`)

```json
{
  "total": 15,
  "active": 14,
  "disabled": 1,
  "online": 12,
  "offline": 3,
  "inUse": 5,
  "idle": 10,
  "lowBattery": 1
}
```

Online/offline and low-battery counters use `CartFleetRules` (`OfflineThresholdSeconds = 360`, `LowBatteryThresholdPct = 10`) — see [cart-fleet.md](cart-fleet.md).
