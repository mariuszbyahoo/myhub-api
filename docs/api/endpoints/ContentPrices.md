# ContentPrices

- **Controller:** `ContentPricesController` — `MyHub.VideoHosting.API/Controllers/ContentPricesController.cs:19`
- **Route prefix:** `[Route("[controller]")]` → `/ContentPrices` (`ContentPricesController.cs:17`)
- **Class-level attributes:** `[Route("[controller]")]`, `[ApiController]` (`:18`). No class-level `[Authorize]`, no `[RestrictOrigin]`.

Returns the active one-time price for a video or collection. Film tiles and collection DTOs already carry `hasOneTimePrice`/`oneTimePrice`, so this endpoint is mainly needed for the Stripe price id used by checkout.

| Method | Route | Auth | Purpose |
|---|---|---|---|
| GET | `/ContentPrices/for?targetType=&targetId=` | anonymous | Active one-time price of a video/collection, or literal `null` |

Conventions: see `Playback.md` header.

---

### `GET /ContentPrices/for`
- **Source:** `MyHub.VideoHosting.API/Controllers/ContentPricesController.cs:32`
- **Auth:** `[AllowAnonymous]` (`:31`).
- **Query params:**

| name | type | required | notes |
|---|---|---|---|
| targetType | `ContentTargetType` | no (missing → `Video` = 0) | `MyHub.VideoHosting.Contracts/Enums/ContentTargetType.cs:7-11`: `Video`=0, `Collection`=1. Query binding accepts the name (`Collection`) or the number (`1`); an unknown name/undefined number → 400 ValidationProblemDetails. |
| targetId | Guid | yes (checked in code) | missing → `Guid.Empty` → 400; non-GUID → 400 ValidationProblemDetails |

- **Response 200 (price exists):** `ContentPriceInfo` — `MyHub.VideoHosting.Contracts/Payments/ContentPriceInfo.cs:7`

| field | type | nullable | notes |
|---|---|---|---|
| id | Guid | no | ContentPrice row id |
| stripePriceId | string | no | Stripe price id (`price_…`) to pass to checkout |
| targetType | int (enum **number** on the wire; no converter) | no | 0 = Video, 1 = Collection |
| targetId | Guid | no | |
| active | bool | no | always true here (`MyHub.VideoHosting.DAL/Repositories/ContentPriceRepository.cs:67-72`) |
| unitAmount | long | yes | minor units, fetched live from Stripe (`:43-45`); null if the Stripe lookup throws (swallowed, `:47`) |
| currency | string | yes | from Stripe (lowercase ISO); null if the lookup throws |

- **Response 200 (no active price):** body is the literal JSON `null` with `Content-Type: application/json` (`:39`) — deliberately not 204 (`:36-38`).
- **Status codes:**

| code | condition | body |
|---|---|---|
| 200 | price found | `ContentPriceInfo` |
| 200 | no active price for target | `null` |
| 400 | `targetId` missing/empty GUID (`:34`) | plain string `targetId is required` |
| 400 | bad `targetType`/`targetId` format | ValidationProblemDetails |

- **Caching:** None set in code.
- **Example:**

```http
GET /ContentPrices/for?targetType=Video&targetId=3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b HTTP/1.1
Host: api.example.com
```
```json
{
  "id": "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d",
  "stripePriceId": "price_1AbCdEfGhIjKlMn",
  "targetType": 0,
  "targetId": "3f2b8c1e-5d4a-4e7b-9a10-2c3d4e5f6a7b",
  "active": true,
  "unitAmount": 2999,
  "currency": "pln"
}
```

#### Notes
- Each call makes a live Stripe API request (`GetPriceById`, `:43`); tiles avoid it by carrying the DB-denormalised `oneTimePrice`.
- `unitAmount`/`currency` here come from Stripe; `oneTimePrice` on tiles comes from the local `ContentPrices` row. They should agree but are read from different sources.
